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
            const int VkQueueGlobalPriorityMedium = 0x100;
            const int VkQueueGlobalPriorityHigh = 0x200;
            const uint VkQueueComputeBit = 0x00000002u;
            nint handle = 0;
            var rc = -1;
            fixed (byte* luidPtr = deviceLuid)
            {
                var luidArg = deviceLuid is not null ? (nint)luidPtr : 0;
                if (preferAsyncCompute && OperatingSystem.IsWindows())
                    rc = NativeMethods.CreateDeviceByCompat2(0, 0, 0, 0, luidArg, VkQueueGlobalPriorityHigh, out handle);
                if (rc != 0 || handle == 0)
                {
                    NativeCheck.ThrowIfFailed(
                        NativeMethods.CreateDeviceByCompat2(0, 0, 0, 0, luidArg, VkQueueGlobalPriorityMedium, out handle),
                        "pyrowave_create_device_by_compat2");
                }
            }
            if (handle == 0)
                throw new PyrowaveException(PyrowaveResult.ErrorGeneric, "pyrowave_create_device_by_compat2 returned a null device");
            if (preferAsyncCompute)
                _ = NativeMethods.DeviceSetQueueType(handle, VkQueueComputeBit);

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

        /// <summary>Vulkan physical device name, when GPU encoding is active.</summary>
        public string? GpuDeviceName => _gpu?.DeviceName;

        /// <summary>Granted Vulkan compute-queue global priority (<c>VkQueueGlobalPriority</c>).</summary>
        public int GlobalComputePriority => NativeMethods.DeviceGetGlobalPriority(Handle);

        /// <summary>Human-readable label for <see cref="GlobalComputePriority"/>.</summary>
        public string GlobalComputePriorityName => GlobalComputePriority switch
        {
            0x400 => "REALTIME",
            0x200 => "HIGH",
            0x100 => "MEDIUM",
            0x080 => "LOW",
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
        /// <c>codec/patches/0014-linux-soname.patch</c> pins the Linux <c>OUTPUT_NAME</c> to match
        /// what <c>DLL_NAME_WITH_SOVERSION</c> produces on Windows. Only the extension differs.
        /// </remarks>
        private static string DllName => OperatingSystem.IsWindows()
            ? "libpyrowave-shared-0.dll"
            : OperatingSystem.IsMacOS()
                ? "libpyrowave-shared-0.dylib"
                : "libpyrowave-shared-0.so";

        private static string? _resolvedPath;
                private static bool _resolved;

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