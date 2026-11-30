using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PyrolinkVR.Platform;

/// <summary>
/// One captured desktop frame: a GPU-resident BGRA surface on the adapter the codec
/// encodes with.
/// </summary>
/// <remarks>
/// <para>
/// This is the hand-off the encode pipeline wants: the frame is never in system memory,
/// so there is no readback and no CPU colour conversion. DXGI duplication already
/// produces a texture on the same GPU the codec uses, which is what makes the whole
/// capture→encode path zero-copy.
/// </para>
/// <para>
/// The native texture is kept alive until the frame is released, because DXGI hands over
/// the same texture every call and it must not be used after the next
/// <c>AcquireNextFrame</c>.
/// </para>
/// </remarks>
public sealed class CapturedFrame : IDisposable
{
    private readonly Action _release;
    private bool _released;

    internal CapturedFrame(int width, int height, nint sharedHandle, long ticks, Action release)
    {
        Width = width;
        Height = height;
        SharedHandle = sharedHandle;
        TimestampTicks = ticks;
        _release = release;
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>
    /// A D3D11 NT handle for the frame texture, usable as
    /// <c>VK_EXTERNAL_MEMORY_HANDLE_TYPE_D3D11_TEXTURE_BIT</c>.
    /// </summary>
    /// <remarks>
    /// Null when the capture backend could not produce a shareable handle, in which case
    /// <see cref="Codec"/> carries the pixels and the caller must upload them itself.
    /// </remarks>
    public nint SharedHandle { get; }

    /// <summary>The frame's capture timestamp, in <see cref="System.Diagnostics.Stopwatch"/> ticks.</summary>
    public long TimestampTicks { get; }

    /// <summary>
    /// A BGRA copy of the frame in system memory, or null when the frame is
    /// GPU-resident only.
    /// </summary>
    /// <remarks>
    /// Present only on the backend that cannot share a texture. It exists so a test build
    /// works before the Vulkan/D3D11 interop path does, and it is the only path that
    /// incurs a readback — so a production profile must not depend on it.
    /// </remarks>
    public byte[]? Codec { get; internal set; }

    /// <summary>
    /// Optional Linux external memory file descriptor (DMA-BUF or OPAQUE_FD) for zero-copy
    /// Vulkan import when <see cref="SharedHandle"/> is zero. Owned by this frame and closed on
    /// <see cref="Dispose"/> when captured via PipeWire, or borrowed from a cached VR target.
    /// </summary>
    public LinuxExternalFrameFd? ExternalFd { get; internal set; }

    internal void Release()
    {
        if (_released) return;
        _released = true;
        _release();
    }

    public void Dispose() => Release();
}

public readonly record struct LinuxExternalFrameFd(
    int Fd,
    bool IsDmaBuf,
    ulong DrmModifier = 0x00FFFFFFFFFFFFFFUL,
    uint Offset = 0,
    uint RowPitch = 0,
    bool IsRgbOrder = false,
    bool SourceIsSrgb = false);

/// <summary>
/// Captures the desktop into GPU surfaces. One instance per capture target, owned by the
/// thread that polls it.
/// </summary>
/// <remarks>
/// Deliberately narrow: it produces frames and nothing else. Rate control, view splitting
/// and encoding all live elsewhere, so this can be swapped for a test-pattern source or
/// for a different OS backend without touching the pipeline.
/// </remarks>
public interface IScreenCapture : IDisposable
{
    int Width { get; }

    int Height { get; }

    /// <summary>
    /// Waits up to <paramref name="timeoutMs"/> for a new frame. Returns null on timeout.
    /// </summary>
    /// <remarks>
    /// Returns a frame that the caller must dispose. Polling rather than an event,
    /// because the caller already has a frame clock and a duplicate wait would just add
    /// a second source of jitter.
    /// </remarks>
    CapturedFrame? TryCapture(int timeoutMs);

    /// <summary>Why capture is unavailable, when it is. Null when it works.</summary>
    string? UnavailableReason { get; }

    /// <summary>
    /// Time the last frame spent being copied into a shareable surface, in milliseconds.
    /// </summary>
    /// <remarks>
    /// Reported rather than measured by the caller because only the backend knows which of
    /// its stages is the copy: DXGI pays an acquire, GDI pays a blit. Zero for a backend
    /// that has no such stage, which is why this has a default.
    /// </remarks>
    double BlitMs => 0;

    /// <summary>
    /// Time the last frame spent coming back from the GPU to system memory, in milliseconds.
    /// </summary>
    /// <remarks>
    /// Zero for a backend that never leaves the GPU. Kept separate from
    /// <see cref="BlitMs"/> because the two have different fixes: a slow blit means the
    /// wrong surface format, a slow readback means the frame should have stayed on the GPU.
    /// </remarks>
    double ReadbackMs => 0;
}

/// <summary>
/// Produces synthetic frames at a fixed size. Used when there is no display, when
/// capture is refused (a locked or protected desktop), and by the test harness.
/// </summary>
/// <remarks>
/// Content is a moving gradient, so a viewer can tell at a glance whether the pipeline is
/// alive, whether the frame rate is real, and whether motion survives the whole path.
/// A static pattern would hide all three.
/// </remarks>
public sealed class TestPatternCapture : IScreenCapture
{
    private readonly byte[] _pixels;
    private long _frame;

    public TestPatternCapture(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 2);
        Width = width;
        Height = height;
        _pixels = new byte[width * height * 4];
    }

    public int Width { get; }

    public int Height { get; }

    public string? UnavailableReason => null;

    public CapturedFrame? TryCapture(int timeoutMs)
    {
        _ = timeoutMs;
        var phase = (int)(_frame++ & 0xFF);

        // BGRA. A rolling diagonal band plus a moving marker: motion is obvious, and a
        // frozen or duplicated frame is equally obvious.
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var i = (y * Width + x) * 4;
                var band = ((x + y + phase * 4) % 128) < 64;
                var marker = Math.Abs(x - Width / 2 - phase * 2) < 24 && Math.Abs(y - Height / 2) < 24;

                var value = marker ? 255 : band ? 200 : 40;
                _pixels[i] = (byte)(marker ? 60 : value);
                _pixels[i + 1] = (byte)value;
                _pixels[i + 2] = (byte)(marker ? 40 : value);
                _pixels[i + 3] = 255;
            }
        }

        var frame = new CapturedFrame(Width, Height, 0, System.Diagnostics.Stopwatch.GetTimestamp(), () => { })
        {
            Codec = (byte[])_pixels.Clone(),
        };
        return frame;
    }

    public void Dispose()
    {
    }
}