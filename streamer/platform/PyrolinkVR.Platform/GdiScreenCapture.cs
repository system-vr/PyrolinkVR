using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PyrolinkVR.Platform;

/// <summary>
/// Desktop capture through GDI <c>BitBlt</c>.
/// </summary>
/// <remarks>
/// <para>
/// This is the <em>bring-up</em> capture path, chosen deliberately over DXGI duplication
/// for the first runnable build. DXGI is the right long-term answer — it hands out a GPU
/// texture on the same adapter the codec encodes with, which is what makes capture→encode
/// zero-copy — but it needs hand-rolled COM vtables, and a mistake there is a crash in
/// native code rather than an exception. GDI is sixty lines of well-documented P/Invoke
/// and it either works or returns a null bitmap.
/// </para>
/// <para>
/// The cost is a GPU→CPU readback per frame, which the final design exists to remove.
/// That is an acceptable trade for a build that runs today, and it is measured rather
/// than assumed: the streamer reports capture cost separately.
/// </para>
/// <para>
/// GDI <c>BitBlt</c> cannot capture exclusive-fullscreen DirectX content, and it returns
/// black for protected surfaces. A game in borderless windowed mode captures correctly,
/// which is how VR streaming is run anyway.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class GdiScreenCapture : IScreenCapture
{
    private nint _screenDc;
    private nint _memoryDc;
    private nint _bitmap;
    private nint _previousObject;
    private readonly int _screenX;
    private readonly int _screenY;
        private readonly int _sourceWidth;
        private readonly int _sourceHeight;
        private readonly byte[] _pixels;
        private bool _disposed;

        private GdiScreenCapture(int width, int height, int sourceWidth, int sourceHeight, int screenX, int screenY)
        {
            Width = width;
            Height = height;
            _sourceWidth = sourceWidth;
            _sourceHeight = sourceHeight;
            _screenX = screenX;
            _screenY = screenY;
            _pixels = new byte[width * height * 4];
        }

        /// <summary>Captured width, which is the requested target width when scaling.</summary>
        public int Width { get; }

        /// <summary>Captured height, which is the requested target height when scaling.</summary>
        public int Height { get; }

        public string? UnavailableReason { get; private set; }

        /// <summary>
        /// Creates a capture of the primary display, or returns null with a reason.
        /// </summary>
        /// <param name="targetWidth">
        /// Request this width from GDI instead of the desktop's. Used to request an
        /// even-sized frame: a desktop is often an odd width (2293 here), and 4:2:0 cannot
        /// encode an odd extent, so the frame would otherwise take a per-pixel scaling path
        /// in the colour converter — measured at 47 ms/frame against 2 ms for the direct path.
        /// </param>
        /// <param name="targetHeight">As <paramref name="targetWidth"/>.</param>
        public static GdiScreenCapture? TryCreate(out string? reason, int targetWidth = 0, int targetHeight = 0)
        {
            reason = null;
            if (!OperatingSystem.IsWindows())
            {
                reason = "GDI capture is Windows-only.";
                return null;
            }

            var sourceWidth = GetSystemMetrics(SmCxScreen);
            var sourceHeight = GetSystemMetrics(SmCyScreen);
            if (sourceWidth <= 0 || sourceHeight <= 0)
            {
                reason = $"no display reported a usable size ({sourceWidth}×{sourceHeight}).";
                return null;
            }

            var width = targetWidth > 0 ? targetWidth : sourceWidth;
            var height = targetHeight > 0 ? targetHeight : sourceHeight;

            var capture = new GdiScreenCapture(width, height, sourceWidth, sourceHeight, 0, 0);

            capture._screenDc = GetDC(0);
            if (capture._screenDc == 0)
            {
                reason = "GetDC(NULL) failed, so the desktop cannot be read.";
                return null;
            }

            capture._memoryDc = CreateCompatibleDC(capture._screenDc);
            if (capture._memoryDc == 0)
            {
                reason = "CreateCompatibleDC failed.";
                capture.Dispose();
                return null;
            }

            capture._bitmap = CreateCompatibleBitmap(capture._screenDc, width, height);
            if (capture._bitmap == 0)
            {
                reason = "CreateCompatibleBitmap failed.";
                capture.Dispose();
                return null;
            }

            capture._previousObject = SelectObject(capture._memoryDc, capture._bitmap);

            // COLORONCOLOR because HALFTONE measured at 44.6 ms/frame versus a fraction of that
            // here: GDI's halftone path does per-pixel work on the CPU and is far slower than
            // its nearest-neighbour path. The resulting aliasing is acceptable for a bring-up
            // build and irrelevant once DXGI duplication replaces this path entirely.
            SetStretchBltMode(capture._memoryDc, ColorOnColor);

            return capture;
        }

        public CapturedFrame? TryCapture(int timeoutMs)
        {
            _ = timeoutMs;
            ObjectDisposedException.ThrowIf(_disposed, this);

            // CAPTUREBLT includes layered windows so overlays and borderless game windows
            // appear instead of leaving holes. StretchBlt does the scaling when the target
            // differs from the desktop, which keeps it out of the colour converter.
            var blitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var blitted = _sourceWidth == Width && _sourceHeight == Height
                ? BitBlt(_memoryDc, 0, 0, Width, Height, _screenDc, _screenX, _screenY, SrcCopy | CaptureBlt)
                : StretchBlt(_memoryDc, 0, 0, Width, Height, _screenDc, _screenX, _screenY, _sourceWidth, _sourceHeight,
                    SrcCopy | CaptureBlt);

            LastBlitMs = (System.Diagnostics.Stopwatch.GetTimestamp() - blitStarted) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            if (!blitted)
                return null;

        var info = new BitmapInfo
        {
            Header = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                Width = Width,
                // Negative height requests top-down rows, matching every other pixel
                // buffer in this codebase. Without it the image arrives upside down.
                Height = -Height,
                Planes = 1,
                BitCount = 32,
                Compression = 0 /* BI_RGB */,
            },
        };

                var getStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                var scanLines = GetDIBits(_memoryDc, _bitmap, 0, (uint)Height, _pixels, ref info, 0 /* DIB_RGB_COLORS */);
                LastGetDIBitsMs = (System.Diagnostics.Stopwatch.GetTimestamp() - getStarted) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (scanLines == 0)
                    return null;

                return new CapturedFrame(Width, Height, 0, System.Diagnostics.Stopwatch.GetTimestamp(), () => { })
                {
                    Codec = (byte[])_pixels.Clone(),
                };
            }

            /// <summary>
            /// Cost of the last <c>GetDIBits</c> call in milliseconds.
            /// </summary>
            /// <remarks>
            /// The two halves of a GDI capture have very different fixes. <c>StretchBlt</c> is GPU
            /// work that DXGI duplication replaces wholesale; <c>GetDIBits</c> is the CPU readback
            /// that only texture import removes. Reporting them separately is what stops the wrong
            /// half being optimised.
            /// </remarks>
            public double LastGetDIBitsMs { get; private set; }

            /// <summary>Cost of the last blit in milliseconds.</summary>
            public double LastBlitMs { get; private set; }

    double IScreenCapture.BlitMs => LastBlitMs;

    double IScreenCapture.ReadbackMs => LastGetDIBitsMs;

    /// <summary>
    /// Whether the primary display size still matches what this capture allocated.
    /// </summary>
    /// <remarks>
    /// A resolution change invalidates the bitmap; the caller recreates the capture when
    /// this goes false rather than reading a stale rectangle.
    /// </remarks>
    public bool MatchesCurrentDisplay =>
            GetSystemMetrics(SmCxScreen) == _sourceWidth && GetSystemMetrics(SmCyScreen) == _sourceHeight;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_memoryDc != 0 && _previousObject != 0)
        {
            SelectObject(_memoryDc, _previousObject);
            _previousObject = 0;
        }
        if (_bitmap != 0) { DeleteObject(_bitmap); _bitmap = 0; }
        if (_memoryDc != 0) { DeleteDC(_memoryDc); _memoryDc = 0; }
        if (_screenDc != 0) { ReleaseDC(0, _screenDc); _screenDc = 0; }
    }

    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;
    private const uint SrcCopy = 0x00CC0020;
    private const uint CaptureBlt = 0x40000000;
        private const int Halftone = 4;
    private const int ColorOnColor = 3;

        [StructLayout(LayoutKind.Sequential)]
        private struct Point
        {
            public int X;
            public int Y;
        }

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern int SetStretchBltMode(nint dc, int mode);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool SetBrushOrgEx(nint dc, int x, int y, nint previous);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool StretchBlt(
            nint destination, int destX, int destY, int destWidth, int destHeight,
            nint source, int sourceX, int sourceY, int sourceWidth, int sourceHeight, uint rop);

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ColorsUsed;
        public uint ColorsImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        // One colour entry for BI_RGB 32bpp; the struct is only read by GDI, so a single
        // element is enough and keeps the layout obvious.
        public uint Colour0;
    }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleBitmap(nint dc, int width, int height);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(
        nint dc, nint bitmap, uint start, uint lines, byte[] bits, ref BitmapInfo info, uint usage);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(nint dest, int x, int y, int width, int height, nint source, int srcX, int srcY, uint rop);
}