using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace PyrolinkVR.Codec;

/// <summary>
/// A Vulkan-capable codec device chosen by the native library's default selection.
/// </summary>
/// <remarks>
/// Creating one initialises a Vulkan instance and selects a physical device, so it is
/// the codec's real entry point and its cheapest meaningful self-check. It is
/// disposable and all encoders/decoders derived from it must be disposed first.
/// </remarks>
public sealed class CodecDevice : IDisposable
{
    private nint _handle;
    private bool _disposed;
    private GpuContext? _gpu;

    private CodecDevice(nint handle) => _handle = handle;

    internal nint Handle
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _handle;
        }
    }

    /// <summary>
    /// Creates a device using the native library's default adapter selection.
    /// </summary>
    /// <exception cref="PyrowaveException">
    /// Thrown with <see cref="PyrowaveResult.ErrorNoVulkan"/> when the machine has no
    /// usable Vulkan device, so callers can report an actionable message rather than
    /// an opaque failure.
    /// </exception>
    public static CodecDevice CreateDefault()
    {
        TryUseBuildTreeOutput();
        NativeCheck.ThrowIfFailed(NativeMethods.CreateDefaultDevice(out var handle), "pyrowave_create_default_device");
        if (handle == 0)
            throw new PyrowaveException(PyrowaveResult.ErrorGeneric, "pyrowave_create_default_device returned a null device");
        return new CodecDevice(handle);
    }

    /// <summary>
    /// Creates a device suitable for GPU-resident encoding: a compute queue at
    /// <see cref="Vulkan.VK_QUEUE_GLOBAL_PRIORITY_MEDIUM"/>, with the Vulkan handles
    /// available for allocating images on the codec's own VkDevice.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is deliberately a separate factory from <see cref="CreateDefault"/> rather
    /// than a flag on it. GPU encoding needs no new native capability — the same device
    /// works — but it does need Vulkan entry points, so failing here should say
    /// "no Vulkan loader" rather than surfacing later as an opaque encode error.
    /// </para>
    /// <para>
    /// The codec must create the VkDevice. A hand-rolled device makes
    /// <c>pyrowave_encoder_create</c> return -1 even on the CPU-only path, because the
    /// codec's context needs features and a PDF2 chain its public API does not expose.
    /// </para>
    /// </remarks>
    /// <param name="preferAsyncCompute">
    /// When true, routes codec submissions onto the Vulkan Async Compute queue
    /// (<c>VK_QUEUE_COMPUTE_BIT</c>) so heavy VR game graphics workloads do not serialize
    /// behind the encoder. Use only on encode-only devices (not devices shared with a
    /// fragment-path <see cref="CodecDecoder"/>, which requires a graphics queue).
    /// </param>
    /// <param name="deviceLuid">
    /// Optional 8-byte DXGI adapter LUID to select a specific GPU (for example, a dedicated
    /// secondary encoder GPU or iGPU). Pass null to use the default adapter.
    /// </param>
    /// <exception cref="PyrowaveException">
    /// <see cref="PyrowaveResult.ErrorNoVulkan"/> when either the codec or the loader
    /// cannot provide what the GPU path needs.
    /// </exception>
    public static unsafe CodecDevice CreateForGpuEncoding(bool preferAsyncCompute = false, byte[]? deviceLuid = null)
    {
        TryUseBuildTreeOutput();
        Vulkan.EnsureLoaded();
        if (!Vulkan.IsAvailable)
            throw new PyrowaveException(
                PyrowaveResult.ErrorNoVulkan,
                "GPU encoding needs the Vulkan loader: " + Vulkan.UnavailableReason);

        if (deviceLuid is not null && deviceLuid.Length != 8)
            throw new ArgumentException("DXGI device LUID must be exactly 8 bytes.", nameof(deviceLuid));

        // On Windows, prefer VK_QUEUE_GLOBAL_PRIORITY_HIGH for encode-only Async Compute
        // devices so wavelet dispatches preempt/interleave ahead of heavy VR game graphics
        // queues, falling back to MEDIUM if the WDDM driver declines elevated priority.
        // Linux stays at MEDIUM to avoid requiring CAP_SYS_NICE.
        // On dual-GPU Windows machines (e.g. Intel UHD 770 + NVIDIA RTX 3080), Vulkan's
        // vkEnumeratePhysicalDevices()[0] is frequently the iGPU, which causes cross-GPU
        // D3D11->Vulkan zero-copy import crashes (0xc0000005). When the caller did not pin
        // a specific adapter LUID, resolve the highest-scoring discrete DXGI GPU first and
        // fall back cleanly to any Vulkan adapter if that LUID has no Vulkan ICD.
        byte[]? effectiveLuid = deviceLuid;
        if (effectiveLuid is null && OperatingSystem.IsWindows())
            effectiveLuid = TryResolvePreferredDiscreteDxgiLuid();

        nint handle = 0;
        var rc = -1;
        if (effectiveLuid is not null)
        {
            fixed (byte* luidPtr = effectiveLuid)
            {
                var luidArg = (nint)luidPtr;
                if (preferAsyncCompute && OperatingSystem.IsWindows())
                    rc = NativeMethods.CreateDeviceByCompat2(0, 0, 0, 0, luidArg, Vulkan.VK_QUEUE_GLOBAL_PRIORITY_HIGH, out handle);
                if (rc != 0 || handle == 0)
                    rc = NativeMethods.CreateDeviceByCompat2(0, 0, 0, 0, luidArg, Vulkan.VK_QUEUE_GLOBAL_PRIORITY_MEDIUM, out handle);
            }
        }
        if (rc != 0 || handle == 0)
        {
            if (preferAsyncCompute && OperatingSystem.IsWindows())
                rc = NativeMethods.CreateDeviceByCompat2(0, 0, 0, 0, 0, Vulkan.VK_QUEUE_GLOBAL_PRIORITY_HIGH, out handle);
            if (rc != 0 || handle == 0)
            {
                NativeCheck.ThrowIfFailed(
                    NativeMethods.CreateDeviceByCompat2(0, 0, 0, 0, 0, Vulkan.VK_QUEUE_GLOBAL_PRIORITY_MEDIUM, out handle),
                    "pyrowave_create_device_by_compat2");
            }
        }
        if (handle == 0)
            throw new PyrowaveException(PyrowaveResult.ErrorGeneric, "pyrowave_create_device_by_compat2 returned a null device");
        if (preferAsyncCompute)
            _ = NativeMethods.DeviceSetQueueType(handle, Vulkan.VK_QUEUE_COMPUTE_BIT);

        var device = new CodecDevice(handle);
        try
        {
            device._gpu = GpuContext.Create(handle);
        }
        catch
        {
            device.Dispose();
            throw;
        }
        return device;
    }

    /// <summary>Whether this device can encode from device-resident images.</summary>
    public bool SupportsGpuEncoding => _gpu is not null;

    /// <summary>
    /// Whether this Vulkan device supports the FP16 compute features required by PyroWave
    /// LogQuant + Compact1 shaders (false on older GPUs such as NVIDIA Pascal GTX 10-series).
    /// </summary>
    public bool SupportsLogQuantCompact1
    {
        get
        {
            try
            {
                return NativeMethods.DeviceSupportsLogQuantCompact1(Handle);
            }
            catch (EntryPointNotFoundException)
            {
                return true;
            }
        }
    }

    private static int _cachedDefaultLogQuantCompact1 = -1;

    /// <summary>
    /// Probes once whether the default Vulkan device supports LogQuant + Compact1 encoding so
    /// handshake negotiation can fall back cleanly to standard v1 on non-FP16 GPUs.
    /// </summary>
    public static bool DefaultDeviceSupportsLogQuantCompact1()
    {
        var cached = Volatile.Read(ref _cachedDefaultLogQuantCompact1);
        if (cached >= 0) return cached != 0;
        try
        {
            using var dev = CreateDefault();
            var supported = dev.SupportsLogQuantCompact1;
            Volatile.Write(ref _cachedDefaultLogQuantCompact1, supported ? 1 : 0);
            return supported;
        }
        catch
        {
            // Do not permanently latch a transient early-boot Vulkan probe failure.
            return false;
        }
    }

    /// <summary>Vulkan physical device name, when GPU encoding is active.</summary>
    public string? GpuDeviceName => _gpu?.DeviceName;

    /// <summary>8-byte Win32 DXGI adapter LUID of the active Vulkan GPU, or null when unavailable.</summary>
    public byte[]? DeviceLuid => _gpu?.DeviceLuid;

    /// <summary>Granted Vulkan compute-queue global priority (<c>VkQueueGlobalPriority</c>).</summary>
    public int GlobalComputePriority => NativeMethods.DeviceGetGlobalPriority(Handle);

    /// <summary>Human-readable label for <see cref="GlobalComputePriority"/>.</summary>
    public string GlobalComputePriorityName => GlobalComputePriority switch
    {
        Vulkan.VK_QUEUE_GLOBAL_PRIORITY_REALTIME => "REALTIME",
        Vulkan.VK_QUEUE_GLOBAL_PRIORITY_HIGH => "HIGH",
        Vulkan.VK_QUEUE_GLOBAL_PRIORITY_MEDIUM => "MEDIUM",
        Vulkan.VK_QUEUE_GLOBAL_PRIORITY_LOW => "LOW",
        var other => $"0x{other:X}",
    };

    /// <summary>The GPU context, or null for a CPU-only device.</summary>
    internal GpuContext Gpu => _gpu ?? throw new InvalidOperationException(
        "This codec device was created with CreateDefault(), which does not retain Vulkan handles. " +
        "Use CreateForGpuEncoding() for GPU-resident encoding.");

    /// <summary>
    /// Whether the native library can be located and loaded at all. This does not
    /// touch Vulkan, so it distinguishes "codec not built" from "no Vulkan device".
    /// </summary>
    public static bool IsLibraryAvailable()
    {
        // Resolve the build tree first: a source checkout keeps the codec outside
        // the application directory, so default probing misses it.
        TryUseBuildTreeOutput();

        try
        {
            // NativeLibrary.TryLoad does not consult the DllImport resolver, so the
            // resolved full path has to be used directly when we have one.
            var name = _resolvedPath ?? NativeMethods.LibraryName;
            return NativeLibrary.TryLoad(name, out var h) && FreeHandle(h);
        }
        catch (DllNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Points the binding at the codec's build-tree output.
    /// </summary>
    /// <remarks>
    /// The codec links Granite and is built outside the application directory, so
    /// default probing cannot find it in a source checkout — that is what the build
    /// tree path is for. In a deployed build the DLL ships beside the executable,
    /// where the default probing finds it on its own. Every host — the streamer, the
    /// bench, the dashboard — needs this, which is why it lives in the library rather
    /// than in each test project. Idempotent and safe to call twice; returns false
    /// only when the library cannot be loaded at all, from neither the build tree nor
    /// beside the executable.
    /// </remarks>
    public static bool TryUseBuildTreeOutput()
    {
        if (_resolved) return true;

        lock (_resolveLock)
        {
            if (_resolved) return true;

            var repo = FindRepoRoot();
            if (repo is not null)
            {
                var outDir = System.IO.Path.Combine(repo, "codec", "build", "stage", "pyrowave", "out-ninja");
                var dll = Directory.Exists(outDir)
                    ? Directory.EnumerateFiles(outDir, DllName, SearchOption.AllDirectories).FirstOrDefault()
                    : null;

                if (dll is not null)
                {
                    _resolvedPath = dll;
                    InstallResolver();
                    _resolved = true;
                    return true;
                }
            }

            // No build tree: a deployed build carries the DLL beside the executable.
            // Verify it actually loads so callers can tell "deployed correctly" from
            // "file missing or wrong architecture".
            var besideExe = System.IO.Path.Combine(AppContext.BaseDirectory, DllName);
            if (!File.Exists(besideExe)) return false;
            try
            {
                if (!NativeLibrary.TryLoad(besideExe, out var probe)) return false;
                FreeHandle(probe);
            }
            catch (DllNotFoundException)
            {
                return false;
            }
            catch (System.BadImageFormatException)
            {
                return false;
            }

            _resolvedPath = besideExe;
            InstallResolver();
            _resolved = true;
            return true;
        }
    }

    private static void InstallResolver()
    {
        // Loaded once and held for the process lifetime: unloading a native library
        // whose function pointers are still cached by the runtime is how you get an
        // access violation on the next call. Routing every DllImport through the
        // verified full path also keeps the load independent of probing quirks.
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(CodecDevice).Assembly, ResolveFromResolvedPath);
        }
        catch (InvalidOperationException)
        {
            // Another resolver was installed first (an older test helper, or a host
            // with its own probing). Theirs wins; do not fight it.
        }
    }

    /// <summary>Full path to the resolved native library (build-tree output or the
    /// beside-the-executable copy), or null when it was not found.</summary>
    public static string? ResolvedLibraryPath => _resolvedPath;

    /// <summary>
    /// The native library's file name on this platform.
    /// </summary>
    /// <remarks>
    /// The base name is the same everywhere — <c>libpyrowave-shared-0</c> — because
    /// <c>codec/patches/build/linux-soname.patch</c> pins the Linux <c>OUTPUT_NAME</c> to match
    /// what <c>DLL_NAME_WITH_SOVERSION</c> produces on Windows. Only the extension differs.
    /// </remarks>
    private static string DllName => OperatingSystem.IsWindows()
        ? "libpyrowave-shared-0.dll"
        : OperatingSystem.IsMacOS()
            ? "libpyrowave-shared-0.dylib"
            : "libpyrowave-shared-0.so";

    private static readonly object _resolveLock = new();
    private static string? _resolvedPath;
    private static volatile bool _resolved;

    private static IntPtr ResolveFromResolvedPath(string name, System.Reflection.Assembly assembly, DllImportSearchPath? searchPath)
        => name == NativeMethods.LibraryName && _resolvedPath is not null
            ? NativeLibrary.Load(_resolvedPath)
            : IntPtr.Zero;

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(System.IO.Path.Combine(dir.FullName, "PyrolinkVR.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    private static bool FreeHandle(nint handle)
    {
        NativeLibrary.Free(handle);
        return true;
    }

    /// <summary>Error text for the "library present but unusable" case.</summary>
    public static string MissingLibraryMessage =>
            $"Native codec library ({DllName}) could not be loaded. " +
            "If this is a source checkout, build it with " +
            (OperatingSystem.IsWindows() ? "scripts\\build-codec.ps1" : "scripts/build-codec.sh") +
            ". If this is a deployed build, the library must sit in the same folder as the executable.";

    /// <summary>
    /// Queries Vulkan hardware timestamp interval reports (DWT, RateControl, Quant, DWT dequant, iDWT)
    /// and memory heap budgets from the native device.
    /// </summary>
    public string[] ReportPerformanceStats(bool reset = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var lines = new List<string>();
        NativeMethods.MessageCallback cb = (_, msgPtr) =>
        {
            var s = Marshal.PtrToStringAnsi(msgPtr);
            if (!string.IsNullOrEmpty(s))
                lines.Add(s);
        };
        var fnPtr = Marshal.GetFunctionPointerForDelegate(cb);
        NativeMethods.DeviceReportPerformanceStats(_handle, fnPtr, 0, reset ? (byte)1 : (byte)0);
        GC.KeepAlive(cb);
        return lines.ToArray();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        // Command pool and images first: the codec's device teardown assumes the GPU is
        // idle, and a live command pool on a destroyed device is a use-after-free.
        _gpu?.Dispose();
        _gpu = null;
        NativeMethods.DeviceDestroy(_handle);
        _handle = 0;
    }

    /// <summary>
    /// Attempts to import a named D3D11 shared fence (<c>Local\...</c>) as a Vulkan timeline
    /// semaphore for GPU-to-GPU capture synchronization, returning null when unavailable.
    /// </summary>
    public GpuExternalFence? TryImportD3D11Fence(string namedNtHandle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_gpu is null || !OperatingSystem.IsWindows())
            return null;
        var sem = _gpu.TryImportD3D11Fence(namedNtHandle);
        return sem != 0 ? new GpuExternalFence(_gpu, sem) : null;
    }

    /// <summary>
    /// Attempts to import a Linux OPAQUE_FD timeline semaphore for GPU-to-GPU synchronization.
    /// </summary>
    public GpuExternalFence? TryImportOpaqueFdSemaphore(int fd)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_gpu is null || !OperatingSystem.IsLinux() || fd < 0)
            return null;
        var sem = _gpu.TryImportOpaqueFdSemaphore(fd);
        return sem != 0 ? new GpuExternalFence(_gpu, sem) : null;
    }

    /// <summary>
    /// Scores a DXGI adapter identically to <c>ScoreDxgiEncoderAdapter</c> / <c>ScoreDxgiVrAdapter</c>
    /// so PyroWave, hwcodec, and vrbridge deterministically choose the same discrete GPU.
    /// </summary>
    internal static int ScoreDxgiAdapter(uint vendorId, ulong dedicatedVideoMemoryBytes, bool isSoftware)
    {
        if (isSoftware || vendorId == 0x1414u || vendorId == 0u)
            return -1;
        var vramMb = dedicatedVideoMemoryBytes / (1024UL * 1024UL);
        var tiebreak = (int)Math.Min(vramMb / 64UL, 500UL);
        if (vendorId == 0x10DEu && vramMb >= 256UL) return 4000 + tiebreak;
        if ((vendorId == 0x1002u || vendorId == 0x1022u) && vramMb >= 512UL) return 3000 + tiebreak;
        if (vendorId == 0x8086u && vramMb >= 1024UL) return 2500 + tiebreak;
        if (vramMb >= 512UL) return 2000 + tiebreak;
        return 1000 + tiebreak;
    }

    private static unsafe byte[]? TryResolvePreferredDiscreteDxgiLuid()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        void* factory = null;
        try
        {
            var iidFactory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
            if (CreateDXGIFactory1(&iidFactory1, &factory) < 0 || factory == null)
                return null;

            var filter = Environment.GetEnvironmentVariable("PYROLINKVR_HWENC_ADAPTER")?.Trim();
            int forcedIndex = -1;
            if (!string.IsNullOrEmpty(filter) && int.TryParse(filter, out var parsedIdx) && parsedIdx >= 0)
                forcedIndex = parsedIdx;

            var factoryVtbl = *(void***)factory;
            var enumAdapters1 = (delegate* unmanaged[Stdcall]<void*, uint, void**, int>)factoryVtbl[12];

            int bestScore = -1;
            byte[]? bestLuid = null;
            for (uint idx = 0; idx < 32; idx++)
            {
                void* adapter = null;
                var hr = enumAdapters1(factory, idx, &adapter);
                if (hr < 0 || adapter == null)
                    break;
                try
                {
                    var adapterVtbl = *(void***)adapter;
                    var getDesc1 = (delegate* unmanaged[Stdcall]<void*, DxgiAdapterDesc1*, int>)adapterVtbl[10];
                    DxgiAdapterDesc1 desc = default;
                    if (getDesc1(adapter, &desc) < 0)
                        continue;
                    var isSw = (desc.Flags & 2u) != 0u;
                    var score = ScoreDxgiAdapter(desc.VendorId, desc.DedicatedVideoMemory, isSw);
                    if (score < 0)
                        continue;
                    if (!string.IsNullOrEmpty(filter))
                    {
                        if (forcedIndex >= 0)
                        {
                            if ((int)idx == forcedIndex) score += 10000;
                        }
                        else
                        {
                            var name = Marshal.PtrToStringUni((nint)desc.Description) ?? string.Empty;
                            if (name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                                score += 10000;
                        }
                    }
                    if (score > bestScore && (desc.AdapterLuidLow != 0 || desc.AdapterLuidHigh != 0))
                    {
                        bestScore = score;
                        bestLuid = new byte[8];
                        BinaryPrimitives.WriteUInt32LittleEndian(bestLuid.AsSpan(0, 4), desc.AdapterLuidLow);
                        BinaryPrimitives.WriteInt32LittleEndian(bestLuid.AsSpan(4, 4), desc.AdapterLuidHigh);
                    }
                }
                finally
                {
                    var release = (delegate* unmanaged[Stdcall]<void*, uint>)(*(void***)adapter)[2];
                    release(adapter);
                }
            }
            return bestLuid;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (factory != null)
            {
                var release = (delegate* unmanaged[Stdcall]<void*, uint>)(*(void***)factory)[2];
                release(factory);
            }
        }
    }

    [DllImport("dxgi.dll")]
    private static extern unsafe int CreateDXGIFactory1(Guid* riid, void** ppFactory);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DxgiAdapterDesc1
    {
        public fixed ushort Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint Flags;
    }
}

/// <summary>
/// Imported Vulkan timeline semaphore backing a shared D3D11 fence for GPU-side waits.
/// </summary>
public sealed class GpuExternalFence : IDisposable
{
    private readonly GpuContext _context;
    private ulong _semaphore;
    private bool _disposed;

    internal GpuExternalFence(GpuContext context, ulong semaphore)
    {
        _context = context;
        _semaphore = semaphore;
    }

    internal ulong Semaphore => _disposed ? 0 : _semaphore;

    /// <summary>
    /// Waits on the host for this timeline semaphore to reach at least <paramref name="value"/>.
    /// Returns true if the semaphore reached the target value before <paramref name="timeoutNs"/>.
    /// </summary>
    public bool Wait(ulong value, ulong timeoutNs = 50_000_000)
        => !_disposed && _semaphore != 0 && _context.WaitTimelineSemaphore(_semaphore, value, timeoutNs);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_semaphore != 0)
        {
            _context.DestroySemaphore(_semaphore);
            _semaphore = 0;
        }
    }
}