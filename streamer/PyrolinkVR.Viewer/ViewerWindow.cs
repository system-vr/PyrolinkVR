using System.Diagnostics;
using System.Drawing.Imaging;
using System.Net;
using System.Runtime.InteropServices;
using PyrolinkVR.Encode;

namespace PyrolinkVR.Viewer;

/// <summary>
/// The bring-up viewer: handshake, receive, reassemble, decode, draw.
/// </summary>
/// <remarks>
/// <para>
/// This is the tool that makes the streamer testable without a headset. It is a window
/// rather than a console counter because the questions worth asking when bringing up a
/// stream are visual: is the image the right way up, are the colours plausible, does motion
/// look smooth, does it tear or freeze.
/// </para>
/// <para>
/// It is not the VR client. It receives and decodes the same wire format the headset will,
/// so the server side is genuinely validated; headset-specific OpenXR and Vulkan
/// presentation live in the native Android client.
/// </para>
/// </remarks>
internal sealed class ViewerWindow : Form
{
    private readonly BringUpHandshakeClient _handshake;
    private readonly IPEndPoint _host;
    private readonly System.Windows.Forms.Timer _pump;
    private readonly Stopwatch _uptime = Stopwatch.StartNew();

    private BringUpClient? _client;
    private Bitmap? _bitmap;
    private byte[] _bgra = [];

    private long _frames;
    private long _datagrams;
    private long _rejected;
    private double _decodeMsTotal;
    private long _lastFrames;
    private long _lastDatagrams;
    private long _lastFpsTimestamp;
    private string _phase = "starting";
    private string? _error;

    public ViewerWindow(BringUpHandshakeClient handshake, IPEndPoint host)
    {
        _handshake = handshake;
        _host = host;

        Text = "PyrolinkVR viewer";
        ClientSize = new Size(960, 540);
        BackColor = Color.Black;
        DoubleBuffered = true;
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;

        // F11 toggles fullscreen; Esc restores. Cheap to add and genuinely useful when you
        // want to judge motion without a title bar in the way.
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.F11)
            {
                FormBorderStyle = FormBorderStyle == FormBorderStyle.None
                    ? FormBorderStyle.Sizable
                    : FormBorderStyle.None;
                WindowState = FormBorderStyle == FormBorderStyle.None
                    ? FormWindowState.Maximized
                    : FormWindowState.Normal;
            }
            else if (e.KeyCode == Keys.Escape && FormBorderStyle == FormBorderStyle.None)
            {
                FormBorderStyle = FormBorderStyle.Sizable;
                WindowState = FormWindowState.Normal;
            }
        };

        _pump = new System.Windows.Forms.Timer { Interval = 1 };
        _pump.Tick += OnTick;
        Shown += (_, _) => _pump.Start();
        _lastFpsTimestamp = Stopwatch.GetTimestamp();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        _pump.Stop();
        try
        {
            if (_client is null)
            {
                Connect();
                return;
            }

            Pump();
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            UpdateTitle();
            _pump.Start();
        }
    }

    private void Connect()
    {
        _phase = "handshaking";
        UpdateTitle();

        byte[] hostKey;
        try
        {
            hostKey = _handshake.Connect(_host, 5000, message => _phase = message);
        }
        catch (TimeoutException)
        {
            _phase = "no streamer";
            _error = $"nothing answered on {_host}. Start the streamer with --host first, then relaunch the viewer.";
            UpdateTitle();
            return;
        }

        // The canvas extent comes from the streamer's handshake reply rather than being assumed:
        // a decoder created at the wrong extent fails to decode, which looks like a transport fault.
                var width = _handshake.CanvasWidth;
                var height = _handshake.CanvasHeight;
                if (width <= 0 || height <= 0)
                {
                    _phase = "bad canvas";
                    _error = $"the streamer announced a {width}x{height} canvas";
                    UpdateTitle();
                    return;
                }

                _client = BringUpClient.Create(
                    _handshake.Socket, _handshake.OwnKeys.PrivateKey, _handshake.OwnKeys.PublicKey,
                    hostKey, width, height);

        _phase = "connected";
        _error = null;
                _canvasWidth = width;
        _canvasHeight = height;
        ClientSize = new Size(Math.Min(width, 1600), Math.Min(height, 900));
                _bitmap = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                _bgra = new byte[width * height * 4];
        UpdateTitle();

                // Restart the pump: OnTick stopped it on entry, and without this the viewer connects
                // and then never receives anything — which presents exactly like a dead transport.
                _pump.Start();
            }

            private int _canvasWidth;
            private int _canvasHeight;

    private void Pump()
    {
        var stats = _client!.Pump(20);
        _datagrams += stats.Datagrams;
        _rejected += stats.Rejected;

        if (stats.DecodedFrame)
        {
            _frames++;
            _decodeMsTotal += stats.DecodeMs;
            Convert(stats.PreviewLuma!, stats.PreviewCb!, stats.PreviewCr!);
            PaintFrame();
            _error = null;
        }

        UpdateTitle();
        _pump.Start();
    }

    /// <summary>NV12 to BGRA using the encoder's own full-range BT.709 coefficients.</summary>
    /// <remarks>
    /// Matching the encoder exactly is deliberate. If the viewer used a different matrix the
    /// picture would look slightly off in a way that is very hard to tell apart from a real
    /// colour bug in the capture→encode path — which is exactly the kind of difference this
    /// tool exists to expose.
    /// </remarks>
    private void Convert(byte[] luma, byte[] cb, byte[] cr)
    {
        var width = _client!.Width;
        var height = _client.Height;
        var chromaWidth = width / 2;

        for (var y = 0; y < height; y++)
        {
            var chromaRow = (y / 2) * chromaWidth;

            for (var x = 0; x < width; x++)
            {
                var source = y * width + x;
                var yValue = luma[source];

                var chromaIndex = chromaRow + x / 2;
                if (chromaIndex >= cb.Length || chromaIndex >= cr.Length)
                    chromaIndex = (cb.Length < cr.Length ? cb.Length : cr.Length) - 1;

                var cbValue = cb[chromaIndex] - 128.0;
                var crValue = cr[chromaIndex] - 128.0;

                var r = yValue + 1.5748 * crValue;
                var b = yValue + 1.8556 * cbValue;
                var g = (yValue - 0.2126 * r - 0.0722 * b) / 0.7152;

                var destination = source * 4;
                _bgra[destination] = Clamp(b);
                _bgra[destination + 1] = Clamp(g);
                _bgra[destination + 2] = Clamp(r);
                _bgra[destination + 3] = 255;
            }
        }
    }

    private void PaintFrame()
    {
        var data = _bitmap!.LockBits(
            new Rectangle(0, 0, _bitmap.Width, _bitmap.Height), ImageLockMode.WriteOnly, _bitmap.PixelFormat);
        try
        {
            var rowBytes = _bitmap.Width * 4;
            for (var y = 0; y < _bitmap.Height; y++)
                Marshal.Copy(_bgra, y * rowBytes, data.Scan0 + y * data.Stride, rowBytes);
        }
        finally
        {
            _bitmap.UnlockBits(data);
        }

        Invalidate();
    }

    private static byte Clamp(double value) => value <= 0 ? (byte)0 : value >= 255 ? (byte)255 : (byte)value;

    private void UpdateTitle()
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = (now - _lastFpsTimestamp) / (double)Stopwatch.Frequency;
        if (elapsed >= 0.5)
        {
            _lastFpsTimestamp = now;
            _lastFps = (_frames - _lastFrames) / elapsed;
            _lastMbps = (_datagrams - _lastDatagrams) * 1448.0 * 8 / elapsed / 1e6;
            _lastFrames = _frames;
            _lastDatagrams = _datagrams;
        }

        var decode = _frames > 0 ? _decodeMsTotal / _frames : 0;
        var health = _lastFps >= 20 ? "" : "  (low)";

        Text = _error is not null
            ? $"PyrolinkVR viewer — {_error}"
            : $"PyrolinkVR viewer — {_phase} — {_lastFps:F1} fps{health} — {_lastMbps:F0} Mbps — " +
              $"frames {_frames} — decode {decode:F2} ms — rejected {_rejected} — {_uptime.Elapsed:mm\\:ss}";
    }

    private double _lastFps;
    private double _lastMbps;

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Color.Black);
        e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;

        if (_bitmap is null)
        {
            using var font = new Font("Consolas", 11f);
            var message = _error ?? _phase;
            var size = e.Graphics.MeasureString(message, font);
            e.Graphics.DrawString(message, font, Brushes.White,
                (ClientSize.Width - size.Width) / 2, (ClientSize.Height - size.Height) / 2);
        }
        else
        {
            // Letterboxed to preserve aspect ratio: a stretched preview would hide a real
            // aspect-ratio bug in the pipeline.
            var scale = Math.Min((double)ClientSize.Width / _bitmap.Width, (double)ClientSize.Height / _bitmap.Height);
            var width = (int)(_bitmap.Width * scale);
            var height = (int)(_bitmap.Height * scale);
            e.Graphics.DrawImage(_bitmap, (ClientSize.Width - width) / 2, (ClientSize.Height - height) / 2, width, height);
        }

        base.OnPaint(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _pump.Dispose();
            _client?.Dispose();
            _handshake.Dispose();
            _bitmap?.Dispose();
        }
        base.Dispose(disposing);
    }
}