using SkiaSharp;
using Svg.Skia;

string repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
var svg = new SKSvg();
var picture = svg.Load(Path.Combine(repo, "logo", "pyrolinkvr_logo.svg"));
if (picture is null) { Console.Error.WriteLine("svg load failed"); return 1; }

// Measured painted bounds, in SVG user units. CullRect reports the 512x360 viewBox, not the
// artwork, and the SVG carries ~137 units of empty space below the headset.
var art = new SKRect(74f, 62f, 439f, 291f);

var bgTop    = new SKColor(0xA5, 0xF3, 0xFC);   // bright ice cyan for crisp silhouette contrast
var bgMid    = new SKColor(0x22, 0xD3, 0xEE);   // vibrant HUD cyan
var bgBase   = new SKColor(0x02, 0x84, 0xC7);   // deep electric sky blue
var cyan     = new SKColor(0x00, 0xE5, 0xFF);   // HUD cyan
var magenta  = new SKColor(0xD9, 0x46, 0xEF);   // HUD magenta accent

void DrawBackgroundGradient(SKCanvas canvas, SKRect rect)
{
    using var fill = new SKPaint { IsAntialias = true };
    fill.Shader = SKShader.CreateLinearGradient(
        new SKPoint(rect.Left, rect.Top),
        new SKPoint(rect.Right, rect.Bottom),
        [bgTop, bgMid, bgBase],
        [0.0f, 0.50f, 1.0f],
        SKShaderTileMode.Clamp);
    canvas.DrawRect(rect, fill);
}

void DrawVisorArtwork(SKCanvas canvas, float cx, float cy, float targetWidth)
{
    float scale = targetWidth / art.Width;
    float drawW = art.Width * scale;
    float drawH = art.Height * scale;

    // Bright icy-white center halo behind the dark visor so silhouette stays crisp at 16px+.
    using (var glow = new SKPaint { IsAntialias = true })
    {
        glow.Shader = SKShader.CreateRadialGradient(
            new SKPoint(cx, cy),
            drawW * 0.62f,
            [new SKColor(0xEC, 0xFE, 0xFF, 0xD8), cyan.WithAlpha(0x40), SKColors.Transparent],
            [0.0f, 0.55f, 1.0f],
            SKShaderTileMode.Clamp);
        canvas.DrawCircle(cx, cy, drawW * 0.62f, glow);
    }

    canvas.Save();
    canvas.Translate(cx - drawW / 2f - art.Left * scale,
                     cy - drawH / 2f - art.Top * scale);
    canvas.Scale(scale);
    canvas.DrawPicture(picture);
    canvas.Restore();
}

void DrawTiled(SKCanvas canvas, int size, float artFraction, float radiusFraction, bool drawRim = false)
{
    float radius = size / radiusFraction;
    float inset = drawRim ? Math.Max(0.75f, size / 128f) : 0f;
    var rect = new SKRect(inset, inset, size - inset, size - inset);
    var rr = new SKRoundRect(rect, radius, radius);

    canvas.Save();
    canvas.ClipRoundRect(rr, SKClipOperation.Intersect, true);
    DrawBackgroundGradient(canvas, rect);
    DrawVisorArtwork(canvas, size / 2f, size / 2f, size * artFraction);
    canvas.Restore();

    if (drawRim)
    {
        using var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke };
        stroke.StrokeWidth = Math.Max(1.5f, size / 44f);
        stroke.Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(size, size),
            [cyan.WithAlpha(0xCC), cyan.WithAlpha(0x38), magenta.WithAlpha(0xB8)],
            [0f, 0.5f, 1f], SKShaderTileMode.Clamp);
        canvas.DrawRoundRect(rr, stroke);
    }
}

byte[] RenderPngBytes(int size, Action<SKCanvas, int> draw)
{
    using var surface = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul));
    var c = surface.Canvas;
    c.Clear(SKColors.Transparent);
    draw(c, size);
    using var image = surface.Snapshot();
    using var data = image.Encode(SKEncodedImageFormat.Png, 100);
    return data.ToArray();
}

void Save(int size, string path, Action<SKCanvas, int> draw)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllBytes(path, RenderPngBytes(size, draw));
    Console.WriteLine($"  {path.Replace(repo + "\\", "")} {size}px");
}

void SaveIco(string path, int[] sizes, Action<SKCanvas, int> draw)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    var images = sizes.Select(s => (Size: s, Bytes: RenderPngBytes(s, draw))).ToList();
    using var fs = File.Create(path);
    using var bw = new BinaryWriter(fs);
    bw.Write((ushort)0); // reserved
    bw.Write((ushort)1); // ICO type
    bw.Write((ushort)images.Count);
    int offset = 6 + images.Count * 16;
    foreach (var (sz, bytes) in images)
    {
        bw.Write((byte)(sz >= 256 ? 0 : sz));
        bw.Write((byte)(sz >= 256 ? 0 : sz));
        bw.Write((byte)0);
        bw.Write((byte)0);
        bw.Write((ushort)1);
        bw.Write((ushort)32);
        bw.Write((uint)bytes.Length);
        bw.Write((uint)offset);
        offset += bytes.Length;
    }
    foreach (var (_, bytes) in images)
        bw.Write(bytes);
    Console.WriteLine($"  {path.Replace(repo + "\\", "")} ({string.Join(",", sizes)}px ICO)");
}

// ---- Android launcher icons (legacy PNG mipmaps + PNG-backed adaptive icons) --------
var res = Path.Combine(repo, "client-android", "app", "res");
var probeRes = Path.Combine(repo, "codec", "android-probe", "app", "res");
foreach (var (dir, px) in new (string, int)[]
{
    ("mipmap-mdpi", 48), ("mipmap-hdpi", 72), ("mipmap-xhdpi", 96),
    ("mipmap-xxhdpi", 144), ("mipmap-xxxhdpi", 192),
})
{
    var sqPath = Path.Combine(res, dir, "ic_launcher.png");
    Save(px, sqPath, (c, s) => DrawTiled(c, s, 0.80f, 5.5f, drawRim: false));
    Directory.CreateDirectory(Path.Combine(probeRes, dir));
    File.Copy(sqPath, Path.Combine(probeRes, dir, "ic_launcher.png"), true);

    var rndPath = Path.Combine(res, dir, "ic_launcher_round.png");
    Save(px, rndPath, (c, s) =>
    {
        using var clip = new SKPath();
        clip.AddCircle(s / 2f, s / 2f, s / 2f);
        c.Save();
        c.ClipPath(clip, SKClipOperation.Intersect, true);
        DrawTiled(c, s, 0.72f, 2f, drawRim: false);
        c.Restore();
    });
    File.Copy(rndPath, Path.Combine(probeRes, dir, "ic_launcher_round.png"), true);
}

// Pure-PNG adaptive icon background + foreground (432x432 = 108dp @ xxxhdpi) with no outer border
// so circular/squircle OS launcher masks never clip a rim.
Save(432, Path.Combine(res, "drawable-nodpi", "ic_launcher_background.png"),
     (c, s) => DrawBackgroundGradient(c, new SKRect(0, 0, s, s)));
Save(432, Path.Combine(res, "drawable-nodpi", "ic_launcher_foreground.png"),
     (c, s) => DrawVisorArtwork(c, s / 2f, s / 2f, s * 0.58f));
Directory.CreateDirectory(Path.Combine(probeRes, "drawable-nodpi"));
File.Copy(Path.Combine(res, "drawable-nodpi", "ic_launcher_background.png"),
          Path.Combine(probeRes, "drawable-nodpi", "ic_launcher_background.png"), true);
File.Copy(Path.Combine(res, "drawable-nodpi", "ic_launcher_foreground.png"),
          Path.Combine(probeRes, "drawable-nodpi", "ic_launcher_foreground.png"), true);

// ---- Splash / in-app mark (borderless; borders are drawn by the app UI chrome) ---------
Save(512, Path.Combine(res, "drawable-nodpi", "logo_mark.png"), (c, s) => DrawTiled(c, s, 0.82f, 6f, drawRim: false));

// Android 12+ system splash clips windowSplashScreenAnimatedIcon inside a centered safe circle
// (~55.5% of the icon canvas = 160dp / 288dp). Place the circular emblem strictly inside
// ~54% on transparency with no border rim so nothing clips.
Save(512, Path.Combine(res, "drawable-nodpi", "splash_icon.png"), (c, s) =>
{
    float discSize = s * 0.54f;
    float ox = (s - discSize) / 2f;
    float oy = (s - discSize) / 2f;
    using var clip = new SKPath();
    clip.AddCircle(s / 2f, s / 2f, discSize / 2f);
    c.Save();
    c.ClipPath(clip, SKClipOperation.Intersect, true);
    c.Translate(ox, oy);
    DrawTiled(c, (int)MathF.Round(discSize), 0.78f, 2f, drawRim: false);
    c.Restore();
});

foreach (int sz in new[] { 128, 256, 512 })
{
    Save(sz, Path.Combine(repo, "logo", $"pyrolinkvr_logo_tile_{sz}.png"),
         (c, s) => DrawTiled(c, s, 0.82f, 6f, drawRim: false));
    Save(sz, Path.Combine(repo, "logo", $"pyrolinkvr_logo_{sz}.png"),
         (c, s) => DrawTiled(c, s, 0.82f, 5.5f, drawRim: false));
}
SaveIco(Path.Combine(repo, "logo", "pyrolinkvr_logo.ico"), [16, 24, 32, 48, 64, 128, 256],
        (c, s) => DrawTiled(c, s, 0.84f, 5f, drawRim: false));
return 0;
