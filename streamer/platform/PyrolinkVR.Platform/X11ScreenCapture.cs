using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PyrolinkVR.Platform;

/// <summary>
/// Captures the X11 root window as 32-bit BGRA frames via <c>libX11</c> and optional MIT-SHM
/// shared memory (<c>libXext</c>).
/// </summary>
/// <remarks>
/// Used on X11 sessions and as the XWayland fallback when the Wayland ScreenCast portal is
/// unavailable or declined. Even dimensions are enforced at capture time to satisfy 4:2:0
/// encoders.
/// </remarks>
public sealed unsafe class X11ScreenCapture : IScreenCapture
{
    private const int ZPixmap = 2;
    private const ulong AllPlanes = ~0UL;
    private const int IpcPrivate = 0;
    private const int IpcCreat0600 = 512 | 0x180; // IPC_CREAT | 0600
    private const int IpcRmid = 0;

    private readonly nint _display;
    private readonly nint _root;
    private readonly nint _xlib;
    private readonly nint _xext;
    private readonly int _rawWidth;
    private readonly int _rawHeight;

    private nint _shmImage;
    private byte* _shmSegInfo; // 32 bytes XShmSegmentInfo
    private int _shmId = -1;
    private nint _shmAddr = -1;
    private bool _shmAttached;
    private bool _useShm;

    private readonly byte[] _pixels;
    private byte[]? _clone;
    private bool _disposed;

    public int Width { get; }
    public int Height { get; }
    public string? UnavailableReason { get; private set; }
    public double ReadbackMs { get; private set; }

    private X11ScreenCapture(
        nint xlib,
        nint xext,
        nint display,
        nint root,
        int rawWidth,
        int rawHeight,
        bool useShm,
        nint shmImage,
        byte* shmSegInfo,
        int shmId,
        nint shmAddr)
    {
        _xlib = xlib;
        _xext = xext;
        _display = display;
        _root = root;
        _rawWidth = rawWidth;
        _rawHeight = rawHeight;
        Width = rawWidth & ~1;
        Height = rawHeight & ~1;
        _useShm = useShm;
        _shmImage = shmImage;
        _shmSegInfo = shmSegInfo;
        _shmId = shmId;
        _shmAddr = shmAddr;
        _shmAttached = useShm;
        _pixels = new byte[Width * Height * 4];
    }

    /// <summary>Opens the X11 display (<c>DISPLAY</c>) and initializes XShm or XGetImage capture.</summary>
    public static X11ScreenCapture? TryCreate(out string? reason)
    {
        if (!OperatingSystem.IsLinux())
        {
            reason = "X11 capture requires Linux";
            return null;
        }

        var displayEnv = Environment.GetEnvironmentVariable("DISPLAY");
        if (string.IsNullOrWhiteSpace(displayEnv))
        {
            reason = "DISPLAY is not set";
            return null;
        }

        if (!NativeLibrary.TryLoad("libX11.so.6", out var xlib) &&
            !NativeLibrary.TryLoad("libX11.so", out xlib))
        {
            reason = "libX11.so.6 not found";
            return null;
        }

        X11Api.EnsureLoaded(xlib);
        var displayPtr = Marshal.StringToCoTaskMemUTF8(displayEnv);
        nint display;
        try
        {
            display = X11Api.XOpenDisplay((byte*)displayPtr);
        }
        finally
        {
            Marshal.FreeCoTaskMem(displayPtr);
        }
        if (display == 0)
        {
            reason = $"XOpenDisplay('{displayEnv}') failed";
            return null;
        }

        var screen = X11Api.XDefaultScreen(display);
        var root = X11Api.XRootWindow(display, screen);

        Span<byte> attrs = stackalloc byte[136];
        attrs.Clear();
        fixed (byte* pAttrs = attrs)
        {
            if (X11Api.XGetWindowAttributes(display, root, pAttrs) == 0)
            {
                X11Api.XCloseDisplay(display);
                reason = "XGetWindowAttributes failed";
                return null;
            }
        }

        var rawW = BitConverter.ToInt32(attrs.Slice(8, 4));
        var rawH = BitConverter.ToInt32(attrs.Slice(12, 4));
        var depth = BitConverter.ToInt32(attrs.Slice(20, 4));
        var visual = (nint)BitConverter.ToInt64(attrs.Slice(24, 8));

        if (rawW < 2 || rawH < 2 || depth < 24)
        {
            X11Api.XCloseDisplay(display);
            reason = $"unsupported X11 root geometry {rawW}x{rawH} depth {depth}";
            return null;
        }

        // Try MIT-SHM first for zero-allocation shared-memory readback.
        nint xext = 0;
        if ((NativeLibrary.TryLoad("libXext.so.6", out xext) || NativeLibrary.TryLoad("libXext.so", out xext)) &&
            X11Api.TryEnsureShmLoaded(xext) &&
            X11Api.XShmQueryExtension(display) != 0)
        {
            var seg = (byte*)Marshal.AllocHGlobal(32);
            NativeMemory.Clear(seg, 32);
            var img = X11Api.XShmCreateImage(display, visual, (uint)depth, ZPixmap, 0, seg, (uint)rawW, (uint)rawH);
            if (img != 0)
            {
                var bytesPerLine = *(int*)(img + 44);
                var shmSize = (nuint)(bytesPerLine * rawH);
                var shmId = X11Api.shmget(IpcPrivate, shmSize, IpcCreat0600);
                if (shmId >= 0)
                {
                    var shmAddr = X11Api.shmat(shmId, 0, 0);
                    if (shmAddr != -1)
                    {
                        *(int*)(seg + 8) = shmId;
                        *(nint*)(seg + 16) = shmAddr;
                        *(int*)(seg + 24) = 0; // readOnly = False
                        *(nint*)(img + 16) = shmAddr;

                        if (X11Api.XShmAttach(display, seg) != 0)
                        {
                            X11Api.XSync(display, 0);
                            // Mark for removal immediately so kernel frees shm even on crash.
                            X11Api.shmctl(shmId, IpcRmid, 0);
                            reason = null;
                            return new X11ScreenCapture(xlib, xext, display, root, rawW, rawH,
                                useShm: true, img, seg, shmId, shmAddr);
                        }
                        // Clear XImage->data before XDestroyImage so libX11 never calls free(shmAddr).
                        *(nint*)(img + 16) = 0;
                        X11Api.shmdt(shmAddr);
                    }
                    X11Api.shmctl(shmId, IpcRmid, 0);
                }
                *(nint*)(img + 16) = 0;
                X11Api.XDestroyImage(img);
            }
            Marshal.FreeHGlobal((nint)seg);
        }

        reason = null;
        return new X11ScreenCapture(xlib, xext, display, root, rawW, rawH,
            useShm: false, 0, null, -1, -1);
    }

    public CapturedFrame? TryCapture(int timeoutMs)
    {
        if (_disposed) return null;

        var start = Stopwatch.GetTimestamp();
        if (_useShm && _shmImage != 0 && _shmSegInfo is not null)
        {
            if (X11Api.XShmGetImage(_display, _root, _shmImage, 0, 0, AllPlanes) == 0)
            {
                // SHM capture failed (e.g. XWayland without MIT-SHM root); fall back to XGetImage.
                _useShm = false;
                return CaptureViaGetImage(start);
            }
            CopyImagePixels(_shmImage);
        }
        else
        {
            return CaptureViaGetImage(start);
        }

        ReadbackMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
        return EmitFrame();
    }

    private CapturedFrame? CaptureViaGetImage(long startTick)
    {
        var img = X11Api.XGetImage(_display, _root, 0, 0, (uint)Width, (uint)Height, AllPlanes, ZPixmap);
        if (img == 0) return null;
        try
        {
            CopyImagePixels(img);
        }
        finally
        {
            X11Api.XDestroyImage(img);
        }
        ReadbackMs = (Stopwatch.GetTimestamp() - startTick) * 1000.0 / Stopwatch.Frequency;
        return EmitFrame();
    }

    private void CopyImagePixels(nint xImage)
    {
        var data = *(byte**)(xImage + 16);
        var stride = *(int*)(xImage + 44);
        var bpp = *(int*)(xImage + 48);
        if (data is null || bpp != 32) return;

        var dstStride = Width * 4;
        if (stride < dstStride) return;
        fixed (byte* dst = _pixels)
        {
            if (stride == dstStride)
            {
                Buffer.MemoryCopy(data, dst, _pixels.Length, (long)Height * dstStride);
            }
            else
            {
                for (var y = 0; y < Height; y++)
                    Buffer.MemoryCopy(data + (long)y * stride, dst + (long)y * dstStride, dstStride, dstStride);
            }
        }
    }

    private CapturedFrame EmitFrame()
    {
        _clone ??= new byte[_pixels.Length];
        Buffer.BlockCopy(_pixels, 0, _clone, 0, _pixels.Length);
        return new CapturedFrame(Width, Height, 0, Stopwatch.GetTimestamp(), static () => { })
        {
            Codec = _clone,
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_shmAttached && _display != 0 && _shmSegInfo is not null)
        {
            try
            {
                X11Api.XShmDetach(_display, _shmSegInfo);
                X11Api.XSync(_display, 0);
            }
            catch { }
            _shmAttached = false;
        }
        if (_shmImage != 0)
        {
            // Clear XImage->data before XDestroyImage so libX11's _XDestroyImage does not
            // call free() on the shmat() shared-memory segment pointer.
            *(nint*)(_shmImage + 16) = 0;
            try { X11Api.XDestroyImage(_shmImage); } catch { }
            _shmImage = 0;
        }
        if (_shmAddr != -1)
        {
            try { X11Api.shmdt(_shmAddr); } catch { }
            _shmAddr = -1;
        }
        if (_shmSegInfo is not null)
        {
            Marshal.FreeHGlobal((nint)_shmSegInfo);
            _shmSegInfo = null;
        }
        if (_display != 0)
        {
            try { X11Api.XCloseDisplay(_display); } catch { }
        }
    }

    private static class X11Api
    {
        private static bool _x11Loaded;
        private static bool _shmLoaded;

        internal static delegate* unmanaged[Cdecl]<byte*, nint> XOpenDisplay;
        internal static delegate* unmanaged[Cdecl]<nint, int> XCloseDisplay;
        internal static delegate* unmanaged[Cdecl]<nint, int> XDefaultScreen;
        internal static delegate* unmanaged[Cdecl]<nint, int, nint> XRootWindow;
        internal static delegate* unmanaged[Cdecl]<nint, nint, byte*, int> XGetWindowAttributes;
        internal static delegate* unmanaged[Cdecl]<nint, nint, int, int, uint, uint, ulong, int, nint> XGetImage;
        internal static delegate* unmanaged[Cdecl]<nint, void> XDestroyImage;
        internal static delegate* unmanaged[Cdecl]<nint, int, int> XSync;

        internal static delegate* unmanaged[Cdecl]<nint, int> XShmQueryExtension;
        internal static delegate* unmanaged[Cdecl]<nint, nint, uint, int, nint, byte*, uint, uint, nint> XShmCreateImage;
        internal static delegate* unmanaged[Cdecl]<nint, byte*, int> XShmAttach;
        internal static delegate* unmanaged[Cdecl]<nint, byte*, int> XShmDetach;
        internal static delegate* unmanaged[Cdecl]<nint, nint, nint, int, int, ulong, int> XShmGetImage;

        [DllImport("libc", EntryPoint = "shmget")]
        internal static extern int shmget(int key, nuint size, int shmflg);

        [DllImport("libc", EntryPoint = "shmat")]
        internal static extern nint shmat(int shmid, nint shmaddr, int shmflg);

        [DllImport("libc", EntryPoint = "shmdt")]
        internal static extern int shmdt(nint shmaddr);

        [DllImport("libc", EntryPoint = "shmctl")]
        internal static extern int shmctl(int shmid, int cmd, nint buf);

        internal static void EnsureLoaded(nint xlib)
        {
            if (_x11Loaded) return;
            XOpenDisplay = (delegate* unmanaged[Cdecl]<byte*, nint>)NativeLibrary.GetExport(xlib, "XOpenDisplay");
            XCloseDisplay = (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(xlib, "XCloseDisplay");
            XDefaultScreen = (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(xlib, "XDefaultScreen");
            XRootWindow = (delegate* unmanaged[Cdecl]<nint, int, nint>)NativeLibrary.GetExport(xlib, "XRootWindow");
            XGetWindowAttributes = (delegate* unmanaged[Cdecl]<nint, nint, byte*, int>)NativeLibrary.GetExport(xlib, "XGetWindowAttributes");
            XGetImage = (delegate* unmanaged[Cdecl]<nint, nint, int, int, uint, uint, ulong, int, nint>)NativeLibrary.GetExport(xlib, "XGetImage");
            XDestroyImage = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(xlib, "XDestroyImage");
            XSync = (delegate* unmanaged[Cdecl]<nint, int, int>)NativeLibrary.GetExport(xlib, "XSync");
            _x11Loaded = true;
        }

        internal static bool TryEnsureShmLoaded(nint xext)
        {
            if (_shmLoaded) return true;
            if (!NativeLibrary.TryGetExport(xext, "XShmQueryExtension", out var q) ||
                !NativeLibrary.TryGetExport(xext, "XShmCreateImage", out var c) ||
                !NativeLibrary.TryGetExport(xext, "XShmAttach", out var a) ||
                !NativeLibrary.TryGetExport(xext, "XShmDetach", out var d) ||
                !NativeLibrary.TryGetExport(xext, "XShmGetImage", out var g))
                return false;

            XShmQueryExtension = (delegate* unmanaged[Cdecl]<nint, int>)q;
            XShmCreateImage = (delegate* unmanaged[Cdecl]<nint, nint, uint, int, nint, byte*, uint, uint, nint>)c;
            XShmAttach = (delegate* unmanaged[Cdecl]<nint, byte*, int>)a;
            XShmDetach = (delegate* unmanaged[Cdecl]<nint, byte*, int>)d;
            XShmGetImage = (delegate* unmanaged[Cdecl]<nint, nint, nint, int, int, ulong, int>)g;
            _shmLoaded = true;
            return true;
        }
    }
}
