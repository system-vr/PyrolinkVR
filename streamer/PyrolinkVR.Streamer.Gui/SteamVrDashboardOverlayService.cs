using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using PyrolinkVR.Platform;

namespace PyrolinkVR.Streamer.Gui;

/// <summary>
/// Manages the optional SteamVR bottom-tray dashboard icon and floating quick-settings panel.
/// Attaches only when both Enabled == true and SteamVR is actively running, and shuts down
/// immediately on VREvent_Quit or when toggled off.
/// </summary>
public sealed class SteamVrDashboardOverlayService : IDisposable
{
    private const string OverlayKey = "pyrolinkvr.dashboard";
    private const string FriendlyName = "PyrolinkVR";
    private const uint PanelWidth = SteamVrDashboardRenderer.Width;
    private const uint PanelHeight = SteamVrDashboardRenderer.Height;

    [StructLayout(LayoutKind.Sequential)]
    private struct PlOverlayEvent
    {
        public int Kind; // 0=none, 1=move, 2=down, 3=up, 4=quit, 5=shown, 6=hidden
        public float X;
        public float Y;
    }

    private static class Native
    {
        private const string Lib = "pyrolinkvr_overlay";

        static Native()
        {
            try
            {
                NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, ResolveLibrary);
            }
            catch (InvalidOperationException)
            {
                // A resolver is already registered for this assembly.
            }
        }

        private static IntPtr ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        {
            if (!string.Equals(libraryName, Lib, StringComparison.Ordinal))
                return IntPtr.Zero;

            if (NativeLibrary.TryLoad(libraryName, assembly, searchPath, out var handle))
                return handle;

            string rel = OperatingSystem.IsWindows()
                ? Path.Combine("overlay", "build", "win64", "pyrolinkvr_overlay.dll")
                : Path.Combine("overlay", "build", "linux64", "libpyrolinkvr_overlay.so");

            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (int depth = 0; depth < 8 && dir is not null; depth++, dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, rel);
                if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out handle))
                    return handle;
            }

            return IntPtr.Zero;
        }

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        public static extern int pl_overlay_init(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string key,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string friendlyName,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string thumbPngPath,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string openVrApiPath,
            float widthMeters,
            uint pixelWidth,
            uint pixelHeight);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        public static extern void pl_overlay_shutdown();

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        public static extern int pl_overlay_is_visible();

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        public static extern int pl_overlay_set_raw_rgba(byte[] rgba, uint width, uint height);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        public static extern int pl_overlay_poll_event(out PlOverlayEvent ev);
    }

    private readonly SteamVrDashboardRenderer _renderer;
    private readonly Func<DashboardTelemetrySnapshot> _getSnapshot;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _loopThread;
    private readonly object _cleanupLock = new();

    private volatile bool _enabled;
    private bool _attached;
    private bool _nativeUnavailable;
    private bool _disposeRequested;
    private bool _loopExited;
    private bool _resourcesDisposed;

    public SteamVrDashboardOverlayService(
        SteamVrDashboardRenderer renderer,
        Func<DashboardTelemetrySnapshot> getSnapshot,
        bool initialEnabled,
        Action<string>? log = null)
    {
        _renderer = renderer;
        _getSnapshot = getSnapshot;
        _log = log ?? Console.WriteLine;
        _enabled = initialEnabled;
        _loopThread = new Thread(() => RunLoop(_cts.Token))
        {
            IsBackground = true,
            Name = "SteamVrDashboardOverlay",
        };
        _loopThread.Start();
    }

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
    }

    private static string ResolveOpenVrApiPath()
    {
        string rel = OperatingSystem.IsWindows()
            ? Path.Combine("bin", "win64", "openvr_api.dll")
            : Path.Combine("bin", "linux64", "libopenvr_api.so");

        foreach (var runtimeDir in SteamVrEnvironment.FindSteamVrRuntimeDirs())
        {
            var candidate = Path.Combine(runtimeDir, rel);
            if (File.Exists(candidate))
                return candidate;
        }
        return string.Empty;
    }

    private static string ResolveThumbPngPath()
    {
        string nextToExe = Path.Combine(AppContext.BaseDirectory, "pyrolinkvr_logo_tile_256.png");
        if (File.Exists(nextToExe))
            return nextToExe;

        // Dev build-tree fallback
        string devLogo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "logo", "pyrolinkvr_logo_tile_256.png"));
        return File.Exists(devLogo) ? devLogo : string.Empty;
    }

    private static HashSet<int> SnapshotVrServerPids()
    {
        var pids = new HashSet<int>();
        foreach (var p in System.Diagnostics.Process.GetProcessesByName("vrserver"))
        {
            try { pids.Add(p.Id); }
            catch { }
            finally { p.Dispose(); }
        }
        return pids;
    }

    private void RunLoop(CancellationToken ct)
    {
        try
        {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_nativeUnavailable)
                {
                    ct.WaitHandle.WaitOne(2000);
                    continue;
                }

                // NEVER call VR_Init while SteamVR is closed (that could force-launch SteamVR).
                bool shouldAttach = _enabled && SteamVrProcessControl.Instance.IsRunning();

                if (!shouldAttach)
                {
                    if (_attached)
                    {
                        Native.pl_overlay_shutdown();
                        _attached = false;
                        _log("  overlay     detached from SteamVR dashboard");
                    }
                    ct.WaitHandle.WaitOne(500);
                    continue;
                }

                if (!_attached)
                {
                    string thumbPath = ResolveThumbPngPath();
                    string openVrPath = ResolveOpenVrApiPath();
                    if (Native.pl_overlay_init(
                        OverlayKey, FriendlyName, thumbPath, openVrPath,
                        2.2f, PanelWidth, PanelHeight) == 1)
                    {
                        _attached = true;
                        _log("  overlay     registered PyrolinkVR icon in SteamVR dashboard tray");
                    }
                    else
                    {
                        ct.WaitHandle.WaitOne(1000);
                        continue;
                    }
                }

                bool quit = false;
                bool dirty = false;
                while (Native.pl_overlay_poll_event(out var ev) == 1)
                {
                    switch (ev.Kind)
                    {
                        case 1: // mouse move
                            dirty |= _renderer.OnHover(ev.X, ev.Y);
                            break;
                        case 2: // mouse down (left trigger click)
                            dirty |= _renderer.OnClick(ev.X, ev.Y);
                            break;
                        case 4: // VREvent_Quit / DriverRequestedQuit
                            quit = true;
                            break;
                        case 5: // OverlayShown
                            dirty = true;
                            break;
                        case 6: // OverlayHidden
                            _renderer.OnHover(-1f, -1f);
                            break;
                    }
                }

                if (quit)
                {
                    var exitingPids = SnapshotVrServerPids();
                    Native.pl_overlay_shutdown();
                    _attached = false;
                    _log("  overlay     detached on SteamVR VREvent_Quit; waiting for vrserver shutdown");

                    // 1. Wait up to 15 s for the exiting vrserver PID(s) to terminate so we never
                    //    call VR_Init while the old vrserver is shutting down (which force-relaunches it).
                    var deadline = Environment.TickCount64 + 15_000;
                    while (!ct.IsCancellationRequested && Environment.TickCount64 < deadline)
                    {
                        var current = SnapshotVrServerPids();
                        if (exitingPids.Count == 0 || !exitingPids.Overlaps(current))
                            break;
                        ct.WaitHandle.WaitOne(250);
                    }

                    // 2. Do NOT call VR_Init until a brand-new vrserver is already running.
                    while (!ct.IsCancellationRequested)
                    {
                        var current = SnapshotVrServerPids();
                        if (current.Count > 0 && !exitingPids.Overlaps(current))
                        {
                            ct.WaitHandle.WaitOne(2000); // Let new vrserver finish driver activation
                            break;
                        }
                        ct.WaitHandle.WaitOne(1000);
                    }
                    continue;
                }

                if (Native.pl_overlay_is_visible() == 1)
                {
                    var snap = _getSnapshot();
                    byte[] rgba = _renderer.Render(snap, force: dirty, out bool updated);
                    if (updated)
                    {
                        Native.pl_overlay_set_raw_rgba(rgba, PanelWidth, PanelHeight);
                    }
                    ct.WaitHandle.WaitOne(100); // ~10 Hz refresh while dashboard is open
                }
                else
                {
                    ct.WaitHandle.WaitOne(250); // idle poll while dashboard is closed
                }
            }
            catch (DllNotFoundException)
            {
                _nativeUnavailable = true;
                _log("  overlay     pyrolinkvr_overlay native library not found; SteamVR dashboard tray disabled");
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log($"  overlay     error: {ex.Message}");
                try { ct.WaitHandle.WaitOne(1000); } catch (ObjectDisposedException) { break; }
            }
        }
        }
        finally
        {
            if (_attached)
            {
                try { Native.pl_overlay_shutdown(); } catch { }
                _attached = false;
            }

            bool disposeNow;
            lock (_cleanupLock)
            {
                _loopExited = true;
                disposeNow = _disposeRequested && !_resourcesDisposed;
                if (disposeNow)
                    _resourcesDisposed = true;
            }
            if (disposeNow)
                DisposeResources();
        }
    }

    public void Dispose()
    {
        lock (_cleanupLock)
        {
            if (_disposeRequested)
                return;
            _disposeRequested = true;
        }

        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        try { _loopThread.Join(1500); } catch { }

        bool disposeNow;
        lock (_cleanupLock)
        {
            disposeNow = _loopExited && !_resourcesDisposed;
            if (disposeNow)
                _resourcesDisposed = true;
        }
        if (disposeNow)
            DisposeResources();
    }

    private void DisposeResources()
    {
        try { _cts.Dispose(); } catch { }
        try { _renderer.Dispose(); } catch { }
    }
}
