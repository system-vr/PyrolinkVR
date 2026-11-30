using System.Runtime.Versioning;

namespace PyrolinkVR.Platform;

/// <summary>
/// The result of picking a capture backend: the capture itself, the canvas it produces, and
/// a note explaining any fallback.
/// </summary>
/// <param name="Capture">The chosen backend. Never null.</param>
/// <param name="Width">Canvas width, already rounded down to even.</param>
/// <param name="Height">Canvas height, already rounded down to even.</param>
/// <param name="Note">Why a fallback happened, or null when the preferred backend worked.</param>
public sealed record ScreenCaptureSelection(
    IScreenCapture Capture,
    int Width,
    int Height,
    string? Note);

/// <summary>
/// Chooses a desktop capture backend for the current platform.
/// </summary>
/// <remarks>
/// <para>
/// The DXGI → GDI → test-pattern chain used to be written inline in
/// <c>BringUpStreamer.Create</c>, which meant the only way to add a backend was to edit the
/// encode pipeline, and the CLI's <c>--list</c> had a second, subtly different copy of the
/// same logic. Both now go through here.
/// </para>
/// <para>
/// The order is a performance order, not a preference: DXGI duplication hands over a
/// GPU-resident texture on the adapter the codec encodes with, so the frame is never in
/// system memory. GDI costs a blit and a readback. The test pattern costs nothing and is
/// only there so a machine with no capturable desktop still produces a stream that proves
/// the rest of the pipeline works.
/// </para>
/// </remarks>
public static class ScreenCaptureFactory
{
    /// <summary>The size of the test pattern used when nothing can be captured.</summary>
    public const int TestPatternWidth = 1280;

    /// <summary>The height of the test pattern used when nothing can be captured.</summary>
    public const int TestPatternHeight = 720;

    /// <summary>
    /// Picks the best available desktop backend.
    /// </summary>
    /// <remarks>
    /// The canvas is the desktop's own size, rounded down to even. It is deliberately not
    /// scaled here: measured on the reference machine, a 1280x720 canvas made by
    /// downscaling a 3440x1440 desktop cost 44 ms of blit against 27 ms at native size, so
    /// asking GDI to shrink is more expensive than capturing every pixel. The even rounding
    /// is the exception and is still worth it, because an odd width forces the converter
    /// onto its bilinear path (47 ms against 2 ms).
    /// </remarks>
    public static ScreenCaptureSelection CreateDesktop()
    {
        if (OperatingSystem.IsLinux())
            return CreateLinuxDesktop();

        if (!OperatingSystem.IsWindows())
            return CreateTestPattern($"desktop capture is not implemented on {(OperatingSystem.IsMacOS() ? "macOS" : "this platform")}");

        var dxgi = DxgiScreenCapture.TryCreate(out var dxgiReason);
        if (dxgi is not null)
            return new ScreenCaptureSelection(dxgi, dxgi.Width & ~1, dxgi.Height & ~1, null);

        var probe = GdiScreenCapture.TryCreate(out var gdiReason);
        if (probe is null)
        {
            return CreateTestPattern(
                $"screen capture unavailable (DXGI: {dxgiReason}; GDI: {gdiReason})");
        }

        var desktopWidth = probe.Width;
        var desktopHeight = probe.Height;
        probe.Dispose();

        var evenWidth = desktopWidth & ~1;
        var evenHeight = desktopHeight & ~1;

        // Re-create only when the rounding actually changed anything, so the common
        // even-desktop case does not pay for a second setup.
        var gdi = evenWidth == desktopWidth && evenHeight == desktopHeight
            ? GdiScreenCapture.TryCreate(out gdiReason)
            : GdiScreenCapture.TryCreate(out gdiReason, evenWidth, evenHeight);

        if (gdi is null)
        {
            return CreateTestPattern(
                $"screen capture unavailable on re-create ({gdiReason}); DXGI: {dxgiReason}");
        }

        return new ScreenCaptureSelection(
            gdi, gdi.Width, gdi.Height,
            $"DXGI duplication unavailable ({dxgiReason}); using GDI capture.");
    }

    private static ScreenCaptureSelection CreateLinuxDesktop()
    {
        string? portalReason = null;
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            var portal = PortalScreenCapture.TryCreate(out portalReason);
            if (portal is not null)
                return new ScreenCaptureSelection(portal, portal.Width, portal.Height, null);

            // X11 capture under XWayland only sees X11 windows and captures a solid black desktop;
            // fall back to a diagnostic pattern when the Wayland portal fails.
            return CreateTestPattern($"Wayland desktop capture unavailable ({portalReason})");
        }

        var x11 = X11ScreenCapture.TryCreate(out var x11Reason);
        if (x11 is not null)
            return new ScreenCaptureSelection(x11, x11.Width, x11.Height, null);

        return CreateTestPattern($"Linux X11 desktop capture unavailable ({x11Reason})");
    }

    /// <summary>
    /// Opens the SteamVR driver's frame source, or returns null with a reason.
    /// </summary>
    /// <remarks>
    /// Platform-neutral on purpose: the driver publishes through a Windows named mapping, so on
    /// any other platform this reports why rather than letting a caller reach a Windows-only type.
    /// Callers that only need the canvas size use this; <see cref="CreateVr"/> is for callers that
    /// want the throw.
    /// </remarks>
    public static IScreenCapture? TryCreateVr(out string? reason)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            reason = "VR mode needs the SteamVR driver, which is not supported on this platform.";
            return null;
        }

        return VrFrameCapture.TryOpen(out reason);
    }

    /// <summary>
    /// Picks the backend for VR mode, which takes stereo frames from the SteamVR driver.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The driver is not publishing frames, or the platform has no VR capture backend.
    /// </exception>
    /// <remarks>
    /// Separate from <see cref="CreateDesktop"/> rather than a flag, because the caller
    /// decides which product it is running: silently switching a desktop stream to a driver
    /// that is not running would look like a broken streamer.
    /// </remarks>
    public static ScreenCaptureSelection CreateVr()
    {
        var vr = TryCreateVr(out var reason);
        if (vr is null)
            throw new InvalidOperationException($"VR mode requested but no frames are available: {reason}");

        return new ScreenCaptureSelection(
            vr, vr.Width, vr.Height,
            $"VR source: SteamVR driver, side-by-side {vr.Width}x{vr.Height}");
    }

    private static ScreenCaptureSelection CreateTestPattern(string reason) =>
        new(new TestPatternCapture(TestPatternWidth, TestPatternHeight),
            TestPatternWidth, TestPatternHeight,
            $"{reason}; sending a test pattern instead.");
}
