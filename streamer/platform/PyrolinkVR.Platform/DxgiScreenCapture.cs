using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PyrolinkVR.Platform;

/// <summary>
/// Desktop capture through DXGI Desktop Duplication.
/// </summary>
/// <remarks>
/// <para>
/// This replaces the GDI <c>BitBlt</c> bring-up path. GDI's blit is a synchronous
/// GPU→CPU readback that measured 16–24 ms/frame on the test machines — over the whole
/// 16.67 ms frame budget by itself. DXGI duplication hands over the desktop as a GPU
/// texture already resident on the adapter, so the only CPU cost is a staging copy,
/// which is an order of magnitude cheaper.
/// </para>
/// <para>
/// The frame is still returned as BGRA bytes in system memory (<see cref="CapturedFrame.Codec"/>),
/// because the bring-up streamer converts on the CPU. The fully zero-copy path — importing
/// the D3D11 texture straight into Vulkan and encoding on the GPU — needs external-memory
/// and timeline-semaphore bindings that the CPU-staging fallback avoids.
/// This backend removes the dominant blit cost today without waiting for that interop.
/// </para>
/// <para>
/// COM is driven through hand-rolled vtables rather than a generated interop assembly:
/// the surface needed is small (factory → adapter → output → duplication, plus a D3D11
/// device and a staging texture) and this keeps the project dependency-free. Every call
/// checks its HRESULT and the backend falls back to GDI when duplication is unavailable
/// (a locked or protected desktop, a remote session, or a driver that refuses it).
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed unsafe class DxgiScreenCapture : IScreenCapture
{
    private void* _device;
    private void* _context;
    private void* _duplication;
    private void* _staging;
    private int _stagingWidth;
    private int _stagingHeight;
    private readonly byte[] _pixels;
    private long _lastReopenAttemptMs;
    private bool _disposed;

    private DxgiScreenCapture(int width, int height)
    {
        Width = width;
        Height = height;
        _pixels = new byte[width * height * 4];
    }

    public int Width { get; }

    public int Height { get; }

    public string? UnavailableReason { get; private set; }

    /// <summary>Cost of the last staging readback (Map + copy + Unmap) in milliseconds.</summary>
    public double LastReadbackMs { get; private set; }

    /// <summary>Cost of the last <c>AcquireNextFrame</c> wait in milliseconds.</summary>
    public double LastAcquireMs { get; private set; }

    double IScreenCapture.BlitMs => LastAcquireMs;

    double IScreenCapture.ReadbackMs => LastReadbackMs;

    /// <summary>
    /// Creates a duplication capture of the primary display, or returns null with a reason.
    /// </summary>
    public static DxgiScreenCapture? TryCreate(out string? reason)
    {
        reason = null;
        if (!OperatingSystem.IsWindows())
        {
            reason = "DXGI capture is Windows-only.";
            return null;
        }

        void* factory = null;
        void* adapter = null;
        void* output = null;
        void* output1 = null;
        void* device = null;
        void* context = null;
        void* duplication = null;

        try
        {
            Guid iidFactory = IidOf("IDXGIFactory1");
            int hr = CreateDXGIFactory1(&iidFactory, &factory);
            if (hr < 0 || factory is null)
            {
                reason = $"CreateDXGIFactory1 failed (0x{hr:X8}).";
                return null;
            }

            hr = EnumAdapters(factory, 0, &adapter);
            if (hr < 0 || adapter is null)
            {
                reason = $"no DXGI adapter (0x{hr:X8}).";
                return null;
            }

            hr = EnumOutputs(adapter, 0, &output);
            if (hr < 0 || output is null)
            {
                reason = $"no DXGI output on the primary adapter (0x{hr:X8}).";
                return null;
            }

            Guid iidOutput1 = IidOf("IDXGIOutput1");
            hr = QueryInterface(output, &iidOutput1, &output1);
            if (hr < 0 || output1 is null)
            {
                reason = $"IDXGIOutput1 not available (0x{hr:X8}).";
                return null;
            }

            // The D3D11 device must be created on the same adapter as the output, or
            // DuplicateOutput returns DXGI_ERROR_UNSUPPORTED.
            hr = D3D11CreateDevice(
                adapter, 0 /* D3D_DRIVER_TYPE_UNKNOWN */, null, 0, null, 0, D3D11SdkVersion,
                &device, null, &context);
            if (hr < 0 || device is null || context is null)
            {
                reason = $"D3D11CreateDevice failed (0x{hr:X8}).";
                return null;
            }

            hr = DuplicateOutput(output1, device, &duplication);
            if (hr < 0 || duplication is null)
            {
                reason = $"DuplicateOutput refused (0x{hr:X8}); the desktop may be locked, protected, or remote.";
                return null;
            }

            // The desktop mode size is the first two uints of DXGI_OUTDUPL_DESC.ModeDesc.
            DxgiOutduplDesc desc = default;
            GetDesc(duplication, &desc);
            int width = (int)desc.ModeWidth;
            int height = (int)desc.ModeHeight;
            if (width <= 0 || height <= 0)
            {
                reason = $"duplication reported an unusable mode ({width}×{height}).";
                return null;
            }

            var capture = new DxgiScreenCapture(width, height)
            {
                _device = device,
                _context = context,
                _duplication = duplication,
            };

            // Ownership transferred to the capture; do not release in the finally below.
            device = null;
            context = null;
            duplication = null;
            return capture;
        }
        finally
        {
            if (duplication is not null) Release(duplication);
            if (context is not null) Release(context);
            if (device is not null) Release(device);
            if (output1 is not null) Release(output1);
            if (output is not null) Release(output);
            if (adapter is not null) Release(adapter);
            if (factory is not null) Release(factory);
        }
    }

    public CapturedFrame? TryCapture(int timeoutMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_duplication is null && !TryReopenDuplication(recreateDevice: _device is null))
            return null;

        var acquireStart = System.Diagnostics.Stopwatch.GetTimestamp();
        DxgiOutduplFrameInfo frameInfo = default;
        void* resource = null;
        int hr = AcquireNextFrame(_duplication, (uint)Math.Max(0, timeoutMs), &frameInfo, &resource);
        LastAcquireMs = Ms(acquireStart);

        if (hr == DXGI_ERROR_WAIT_TIMEOUT)
            return null;
        if (hr < 0 || resource is null)
        {
            // ACCESS_LOST / DEVICE_REMOVED / DEVICE_RESET / INVALID_CALL occur on UAC secure
            // desktop, lock screen, HDR toggles, or display mode changes. Tear down the stale
            // duplication and re-acquire in-place so desktop streaming never wedges permanently.
            if (hr == DXGI_ERROR_ACCESS_LOST ||
                hr == DXGI_ERROR_INVALID_CALL ||
                hr == DXGI_ERROR_DEVICE_REMOVED ||
                hr == DXGI_ERROR_DEVICE_RESET)
            {
                bool recreateDevice = hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET;
                ReleaseDuplication(releaseDevice: recreateDevice);
                TryReopenDuplication(recreateDevice);
            }
            return null;
        }

        try
        {
            void* texture = null;
            Guid iidTexture = IidOf("ID3D11Texture2D");
            hr = QueryInterface(resource, &iidTexture, &texture);
            if (hr < 0 || texture is null)
                return null;

            try
            {
                D3D11Texture2DDesc texDesc = default;
                GetTextureDesc(texture, &texDesc);

                if (!EnsureStaging((int)texDesc.Width, (int)texDesc.Height))
                    return null;

                // CopyResource is a GPU-side copy into a CPU-readable staging texture; it is
                // the cheap replacement for GDI's synchronous BitBlt readback.
                CopyResource(_context, _staging, texture);

                var readStart = System.Diagnostics.Stopwatch.GetTimestamp();
                D3D11MappedSubresource mapped = default;
                hr = Map(_context, _staging, 0, D3D11MapRead, 0, &mapped);
                if (hr < 0 || mapped.PData is null)
                {
                    LastReadbackMs = Ms(readStart);
                    return null;
                }

                int srcPitch = (int)mapped.RowPitch;
                int dstPitch = Width * 4;
                int rows = Math.Min(Height, (int)texDesc.Height);
                int copyWidth = Math.Min(Width, (int)texDesc.Width) * 4;
                byte* src = (byte*)mapped.PData;
                fixed (byte* dst = _pixels)
                {
                    for (int y = 0; y < rows; y++)
                        Buffer.MemoryCopy(src + (long)y * srcPitch, dst + (long)y * dstPitch, copyWidth, copyWidth);
                }

                Unmap(_context, _staging, 0);
                LastReadbackMs = Ms(readStart);

                return new CapturedFrame(Width, Height, 0, System.Diagnostics.Stopwatch.GetTimestamp(), () => { })
                {
                    Codec = (byte[])_pixels.Clone(),
                };
            }
            finally
            {
                if (texture is not null) Release(texture);
            }
        }
        finally
        {
            if (resource is not null) Release(resource);
            ReleaseFrame(_duplication);
        }
    }

    private void ReleaseDuplication(bool releaseDevice)
    {
        if (_duplication is not null) { Release(_duplication); _duplication = null; }
        if (releaseDevice)
        {
            if (_staging is not null) { Release(_staging); _staging = null; _stagingWidth = 0; _stagingHeight = 0; }
            if (_context is not null) { Release(_context); _context = null; }
            if (_device is not null) { Release(_device); _device = null; }
        }
    }

    private bool TryReopenDuplication(bool recreateDevice)
    {
        long nowMs = Environment.TickCount64;
        if (_lastReopenAttemptMs != 0 && (nowMs - _lastReopenAttemptMs) < ReopenCooldownMs)
            return false;
        _lastReopenAttemptMs = nowMs;

        void* factory = null;
        void* adapter = null;
        void* output = null;
        void* output1 = null;
        void* newDevice = null;
        void* newContext = null;
        void* duplication = null;

        try
        {
            Guid iidFactory = IidOf("IDXGIFactory1");
            if (CreateDXGIFactory1(&iidFactory, &factory) < 0 || factory is null)
                return false;
            if (EnumAdapters(factory, 0, &adapter) < 0 || adapter is null)
                return false;
            if (EnumOutputs(adapter, 0, &output) < 0 || output is null)
                return false;
            Guid iidOutput1 = IidOf("IDXGIOutput1");
            if (QueryInterface(output, &iidOutput1, &output1) < 0 || output1 is null)
                return false;

            bool needDevice = recreateDevice || _device is null || _context is null;
            if (!needDevice)
            {
                int dupHr = DuplicateOutput(output1, _device, &duplication);
                if (dupHr < 0 || duplication is null)
                {
                    // Old device may have been invalidated across an adapter/driver reset; retry with fresh device.
                    needDevice = true;
                }
            }

            if (needDevice)
            {
                if (D3D11CreateDevice(
                        adapter, 0, null, 0, null, 0, D3D11SdkVersion,
                        &newDevice, null, &newContext) < 0 || newDevice is null || newContext is null)
                {
                    return false;
                }
                if (DuplicateOutput(output1, newDevice, &duplication) < 0 || duplication is null)
                {
                    return false;
                }
                ReleaseDuplication(releaseDevice: true);
                _device = newDevice;
                _context = newContext;
                newDevice = null;
                newContext = null;
            }

            _duplication = duplication;
            duplication = null;
            Array.Clear(_pixels);
            return true;
        }
        finally
        {
            if (duplication is not null) Release(duplication);
            if (newContext is not null) Release(newContext);
            if (newDevice is not null) Release(newDevice);
            if (output1 is not null) Release(output1);
            if (output is not null) Release(output);
            if (adapter is not null) Release(adapter);
            if (factory is not null) Release(factory);
        }
    }

    private bool EnsureStaging(int width, int height)
    {
        if (_staging is not null && _stagingWidth == width && _stagingHeight == height)
            return true;

        if (_staging is not null)
        {
            Release(_staging);
            _staging = null;
        }

        var desc = new D3D11Texture2DDesc
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDescCount = 1,
            SampleDescQuality = 0,
            Usage = D3D11UsageStaging,
            BindFlags = 0,
            CPUAccessFlags = D3D11CpuAccessRead,
            MiscFlags = 0,
        };

        void* staging = null;
        int hr = CreateTexture2D(_device, &desc, null, &staging);
        if (hr < 0 || staging is null)
            return false;

        _staging = staging;
        _stagingWidth = width;
        _stagingHeight = height;
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_staging is not null) { Release(_staging); _staging = null; }
        if (_duplication is not null) { Release(_duplication); _duplication = null; }
        if (_context is not null) { Release(_context); _context = null; }
        if (_device is not null) { Release(_device); _device = null; }
    }

    private static double Ms(long startTicks) =>
        (System.Diagnostics.Stopwatch.GetTimestamp() - startTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    // ---- COM plumbing ----------------------------------------------------------
    //
    // Each interface method is invoked through its vtable slot with an explicit
    // function-pointer signature. Pointer types cannot be generic type arguments, so
    // the calls are spelled out per signature rather than routed through one generic.

    private static void** Vtable(void* self) => *(void***)self;

    private static Guid IidOf(string name) => name switch
    {
        "IDXGIFactory1" => new Guid("770aae78-f26f-4dba-a829-253c83d1b387"),
        "IDXGIOutput1" => new Guid("00cddea8-939b-4b83-a340-a685226666cc"),
        "ID3D11Texture2D" => new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c"),
        _ => throw new ArgumentException($"unknown IID {name}"),
    };

    private static void Release(void* self)
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, uint>)Vtable(self)[2];
        fn(self);
    }

    private static int QueryInterface(void* self, Guid* iid, void** outObject)
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, Guid*, void**, int>)Vtable(self)[0];
        return fn(self, iid, outObject);
    }

    private static int EnumAdapters(void* factory, uint index, void** adapter)
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, uint, void**, int>)Vtable(factory)[7];
        return fn(factory, index, adapter);
    }

    private static int EnumOutputs(void* adapter, uint index, void** output)
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, uint, void**, int>)Vtable(adapter)[7];
        return fn(adapter, index, output);
    }

    private static int DuplicateOutput(void* output1, void* device, void** duplication)
    {
            // IDXGIOutput1: IUnknown(3) + IDXGIObject(4) + IDXGIOutput(12) + GetDisplayModeList1,
            // FindClosestMatchingMode1, GetDisplaySurfaceData1 (3) = slot 22.
            var fn = (delegate* unmanaged[Stdcall]<void*, void*, void**, int>)Vtable(output1)[22];
        return fn(output1, device, duplication);
    }

    private static void GetDesc(void* duplication, DxgiOutduplDesc* desc)
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, DxgiOutduplDesc*, void>)Vtable(duplication)[7];
        fn(duplication, desc);
    }

    private static int AcquireNextFrame(void* duplication, uint timeoutMs, DxgiOutduplFrameInfo* info, void** resource)
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, uint, DxgiOutduplFrameInfo*, void**, int>)Vtable(duplication)[8];
        return fn(duplication, timeoutMs, info, resource);
    }

    private static void ReleaseFrame(void* duplication)
    {
            // IDXGIOutputDuplication: IUnknown(3) + IDXGIObject(4) + GetDesc, AcquireNextFrame,
            // GetFrameDirtyRects, GetFrameMoveRects, GetFramePointerShape, MapDesktopSurface,
            // UnMapDesktopSurface (7) = slot 14.
            var fn = (delegate* unmanaged[Stdcall]<void*, int>)Vtable(duplication)[14];
        fn(duplication);
    }

    private static void GetTextureDesc(void* texture, D3D11Texture2DDesc* desc)
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, D3D11Texture2DDesc*, void>)Vtable(texture)[10];
        fn(texture, desc);
    }

    private static void CopyResource(void* context, void* dst, void* src)
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, void*, void*, void>)Vtable(context)[47];
        fn(context, dst, src);
    }

    private static int Map(void* context, void* resource, uint subresource, uint mapType, uint flags, D3D11MappedSubresource* mapped)
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, void*, uint, uint, uint, D3D11MappedSubresource*, int>)Vtable(context)[14];
        return fn(context, resource, subresource, mapType, flags, mapped);
    }

    private static void Unmap(void* context, void* resource, uint subresource)
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, void*, uint, void>)Vtable(context)[15];
        fn(context, resource, subresource);
    }

    private static int CreateTexture2D(void* device, D3D11Texture2DDesc* desc, void* initialData, void** texture)
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, D3D11Texture2DDesc*, void*, void**, int>)Vtable(device)[5];
        return fn(device, desc, initialData, texture);
    }

    private const int D3D11SdkVersion = 7;
    private const uint D3D11MapRead = 1;
    private const uint D3D11UsageStaging = 3;
    private const uint D3D11CpuAccessRead = 0x20000;
    private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    private const int DXGI_ERROR_INVALID_CALL = unchecked((int)0x887A0001);
    private const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
    private const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);
    private const int DXGI_ERROR_ACCESS_LOST = unchecked((int)0x887A0026);
    private const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
    private const long ReopenCooldownMs = 250;

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(Guid* riid, void** ppFactory);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        void* adapter, int driverType, void* software, uint flags,
        int* featureLevels, uint featureLevelsCount, uint sdkVersion,
        void** device, int* featureLevel, void** context);

    // DXGI_OUTDUPL_DESC begins with a DXGI_MODE_DESC whose first two fields are the
    // mode width and height; the remaining fields are read but not used here.
    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiOutduplDesc
    {
        public uint ModeWidth;
        public uint ModeHeight;
        public uint RefreshNumerator;
        public uint RefreshDenominator;
        public uint Format;
        public uint ScanlineOrder;
        public uint Scaling;
        public uint Rotation;
        public uint DesktopCoordinatesInMode;
        public uint ModeDescAdditional;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiOutduplFrameInfo
    {
        public long LastPresentTime;
        public long LastMouseUpdateTime;
        public uint AccumulatedFrames;
        public uint RectsCoalesced;
        public uint ProtectedContentMaskedOut;
        public long TotalMetadataBufferSize;
        public uint PointerPositionBufferSize;
        public uint PointerShapeBufferSize;
        public uint LastMouseUpdateInPresent;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11Texture2DDesc
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public uint Format;
        public uint SampleDescCount;
        public uint SampleDescQuality;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11MappedSubresource
    {
        public void* PData;
        public uint RowPitch;
        public uint DepthPitch;
    }
}