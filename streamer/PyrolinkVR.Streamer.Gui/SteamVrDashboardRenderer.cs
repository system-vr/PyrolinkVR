using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using PyrolinkVR.Encode;
using SkiaSharp;

namespace PyrolinkVR.Streamer.Gui;

public readonly record struct DashboardTelemetrySnapshot(
    string StateText,
    bool IsStreaming,
    string HeadsetName,
    int BatteryPercent,
    bool BatteryCharging,
    double Fps,
    double MeanMbps,
    double ConfiguredMbps,
    double ActiveAbrMbps,
    double EncodeMs,
    double DriverMs,
    bool UsesGpuEncode,
    MotionReprojectionMode MotionReprojection,
    bool HudEnabled,
    string? FeedbackMessage,
    double BaseAbrMbps = 0.0);

/// <summary>
/// Renders a 1280x800 RGBA8 VR-friendly quick-control dashboard for the SteamVR overlay
/// using SkiaSharp, styled to match PyrolinkVR's desktop streamer and in-VR lobby theme.
/// </summary>
public sealed class SteamVrDashboardRenderer : IDisposable
{
    public const int Width = 1280;
    public const int Height = 800;

    // PyrolinkVR palette tokens (matching App.axaml, MainWindow.axaml, and VrLobbyUi.kt)
    private static readonly SKColor OuterTop = new(0x07, 0x0D, 0x19, 0xF5);
    private static readonly SKColor OuterBottom = new(0x05, 0x08, 0x11, 0xF8);
    private static readonly SKColor HeaderTop = new(0x0D, 0x1A, 0x2E, 0xF0);
    private static readonly SKColor HeaderBottom = new(0x09, 0x12, 0x21, 0xF2);
    private static readonly SKColor CardTop = new(0x0D, 0x17, 0x29, 0xEE);
    private static readonly SKColor CardBottom = new(0x09, 0x10, 0x1C, 0xF2);
    private static readonly SKColor FooterBg = new(0x08, 0x11, 0x1E, 0xF2);

    private static readonly SKColor CyanBright = new(0x00, 0xE5, 0xFF);
    private static readonly SKColor CyanText = new(0x22, 0xD3, 0xEE);
    private static readonly SKColor CyanHover = new(0x67, 0xE8, 0xF9);
    private static readonly SKColor CyanBorderDim = new(0x0E, 0x74, 0x90);
    private static readonly SKColor MagentaAccent = new(0xD9, 0x46, 0xEF);
    private static readonly SKColor MagentaText = new(0xE8, 0x79, 0xF9);
    private static readonly SKColor MagentaHover = new(0xF0, 0xAB, 0xFC);
    private static readonly SKColor PurpleBorder = new(0x6B, 0x21, 0xA8);
    private static readonly SKColor CrimsonBorder = new(0xBE, 0x18, 0x5D);
    private static readonly SKColor CrimsonHover = new(0xF4, 0x72, 0xB6);

    private static readonly SKColor CardBorder = new(0x16, 0x35, 0x4E);
    private static readonly SKColor HeaderBorder = new(0x1D, 0x4E, 0x73);
    private static readonly SKColor PillBg = new(0x08, 0x13, 0x22);
    private static readonly SKColor PillBorder = new(0x19, 0x42, 0x62);
    private static readonly SKColor BadgeBg = new(0x0B, 0x2A, 0x3E);

    private static readonly SKColor TextPrimary = new(0xF0, 0xF6, 0xFA);
    private static readonly SKColor TextSecondary = new(0xD4, 0xE4, 0xF4);
    private static readonly SKColor TextMuted = new(0x7E, 0xA2, 0xC0);
    private static readonly SKColor StatusIdle = new(0x64, 0x74, 0x8B);
    private static readonly SKColor AmberWarn = new(0xFB, 0xBF, 0x24);

    private readonly Action<int> _onAdjustBitrate;
    private readonly Action _onCycleMotionReprojection;
    private readonly Action _onToggleHud;
    private readonly Action _onExportLogs;
    private readonly Action _onDisconnect;

    private readonly SKBitmap _bitmap;
    private readonly SKCanvas _canvas;
    private readonly SKImage? _logoImage;
    private readonly string _versionBadge;

    private readonly SKTypeface _uiBoldTypeface;
    private readonly SKTypeface _uiRegularTypeface;
    private readonly SKTypeface _monoRegularTypeface;
    private readonly SKTypeface _monoBoldTypeface;

    private readonly SKFont _titleFont;
    private readonly SKFont _badgeFont;
    private readonly SKFont _subFont;
    private readonly SKFont _sectionFont;
    private readonly SKFont _cardLabelFont;
    private readonly SKFont _cardValFont;
    private readonly SKFont _cardSubFont;
    private readonly SKFont _btnLabelFont;
    private readonly SKFont _btnSubFont;
    private readonly SKFont _pillFont;
    private readonly SKFont _footerFont;

    private readonly byte[] _rgbaBuffer = new byte[Width * Height * 4];
    private readonly List<ButtonHit> _buttons = new();
    private readonly object _lock = new();

    private int _hoveredIndex = -1;
    private DashboardTelemetrySnapshot _lastSnap;
    private bool _hasRendered;

    private readonly record struct ButtonHit(
        SKRect Rect,
        string Label,
        string? SubLabel,
        SKColor Fill,
        SKColor HoverFill,
        SKColor Border,
        SKColor HoverBorder,
        SKColor LabelColor,
        SKColor SubLabelColor,
        bool Active,
        Action OnClick);

    public SteamVrDashboardRenderer(
        Action<int> onAdjustBitrate,
        Action onCycleMotionReprojection,
        Action onToggleHud,
        Action onExportLogs,
        Action onDisconnect)
    {
        _onAdjustBitrate = onAdjustBitrate;
        _onCycleMotionReprojection = onCycleMotionReprojection;
        _onToggleHud = onToggleHud;
        _onExportLogs = onExportLogs;
        _onDisconnect = onDisconnect;

        _bitmap = new SKBitmap(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        _canvas = new SKCanvas(_bitmap);
        _logoImage = TryLoadLogoImage();
        _versionBadge = ResolveVersionBadge();

        _uiBoldTypeface = ResolveTypeface(SKFontStyle.Bold, "Segoe UI", "DejaVu Sans");
        _uiRegularTypeface = ResolveTypeface(SKFontStyle.Normal, "Segoe UI", "DejaVu Sans");
        _monoRegularTypeface = ResolveTypeface(SKFontStyle.Normal, "Consolas", "DejaVu Sans Mono");
        _monoBoldTypeface = ResolveTypeface(SKFontStyle.Bold, "Consolas", "DejaVu Sans Mono");

        _titleFont = new SKFont(_uiBoldTypeface, 36f);
        _badgeFont = new SKFont(_monoBoldTypeface, 17f);
        _subFont = new SKFont(_monoRegularTypeface, 18f);
        _sectionFont = new SKFont(_monoBoldTypeface, 19f);
        _cardLabelFont = new SKFont(_monoBoldTypeface, 16f);
        _cardValFont = new SKFont(_monoBoldTypeface, 38f);
        _cardSubFont = new SKFont(_monoRegularTypeface, 16f);
        _btnLabelFont = new SKFont(_monoBoldTypeface, 23f);
        _btnSubFont = new SKFont(_monoBoldTypeface, 18f);
        _pillFont = new SKFont(_monoBoldTypeface, 19f);
        _footerFont = new SKFont(_monoRegularTypeface, 19f);
    }

    private static string ResolveVersionBadge()
    {
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        return ver is not null ? $"LINK v{ver.Major}.{ver.Minor:00}" : "LINK";
    }

    private static SKImage? TryLoadLogoImage()
    {
        try
        {
            string nextToExe = Path.Combine(AppContext.BaseDirectory, "pyrolinkvr_logo_tile_256.png");
            if (File.Exists(nextToExe))
                return SKImage.FromEncodedData(nextToExe);

            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (int depth = 0; depth < 8 && dir is not null; depth++, dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, "logo", "pyrolinkvr_logo_tile_256.png");
                if (File.Exists(candidate))
                    return SKImage.FromEncodedData(candidate);
            }
        }
        catch
        {
            // Logo is optional; header still renders cleanly without it.
        }
        return null;
    }

    private static SKTypeface ResolveTypeface(SKFontStyle style, params string[] families)
    {
        foreach (var family in families)
        {
            var tf = SKTypeface.FromFamilyName(family, style);
            if (tf is not null)
                return tf;
        }
        return SKTypeface.Default;
    }

    public bool OnHover(float x, float y)
    {
        lock (_lock)
        {
            int idx = FindButton(x, y);
            bool changed = idx != _hoveredIndex;
            _hoveredIndex = idx;
            return changed;
        }
    }

    public bool OnClick(float x, float y)
    {
        Action? toInvoke = null;
        lock (_lock)
        {
            int idx = FindButton(x, y);
            _hoveredIndex = idx;
            if (idx >= 0 && idx < _buttons.Count)
                toInvoke = _buttons[idx].OnClick;
        }
        if (toInvoke is not null)
        {
            try { toInvoke(); } catch { }
            return true;
        }
        return false;
    }

    public byte[] Render(in DashboardTelemetrySnapshot snap, bool force, out bool updated)
    {
        lock (_lock)
        {
            if (!force && _hasRendered && snap.Equals(_lastSnap))
            {
                updated = false;
                return _rgbaBuffer;
            }
            _lastSnap = snap;
            _hasRendered = true;
            updated = true;

            RebuildButtons(snap);
            DrawFrame(snap);

            IntPtr ptr = _bitmap.GetPixels();
            Marshal.Copy(ptr, _rgbaBuffer, 0, _rgbaBuffer.Length);
            return _rgbaBuffer;
        }
    }

    private int FindButton(float x, float y)
    {
        for (int i = 0; i < _buttons.Count; i++)
        {
            if (_buttons[i].Rect.Contains(x, y))
                return i;
        }
        return -1;
    }

    private void RebuildButtons(in DashboardTelemetrySnapshot snap)
    {
        _buttons.Clear();

        // Neutral ToolBtn (matches App.axaml ToolBtn & VrLobbyUi default)
        var toolFill = new SKColor(0x0A, 0x16, 0x26);
        var toolHover = new SKColor(0x12, 0x39, 0x52);
        var toolBorder = new SKColor(0x1D, 0x47, 0x69);
        var toolText = new SKColor(0xCB, 0xE5, 0xF6);

        // Active Cyan ToolBtnPrimary (matches App.axaml ToolBtnPrimary & VrLobbyUi selected)
        var cyanFill = new SKColor(0x0B, 0x35, 0x4C);
        var cyanHoverFill = new SKColor(0x0E, 0x46, 0x63);
        var cyanLabel = new SKColor(0xEC, 0xFE, 0xFF);

        // Magenta action (matches VrLobbyUi EXPORT LOG)
        var magFill = new SKColor(0x1B, 0x10, 0x30);
        var magHoverFill = new SKColor(0x2B, 0x18, 0x4C);
        var magLabel = new SKColor(0xF5, 0xD0, 0xFE);

        // Crimson-rose disconnect (matches MainWindow Stop Streamer #BE185D)
        var dangerFill = new SKColor(0x2A, 0x0C, 0x1D);
        var dangerHoverFill = new SKColor(0x4A, 0x12, 0x30);
        var dangerLabel = new SKColor(0xFF, 0xE4, 0xE6);
        var dangerSub = new SKColor(0xFD, 0xA4, 0xAF);

        // Row 1 (y = 378..500): Bitrate -50, Bitrate +50, Motion Reprojection
        _buttons.Add(new ButtonHit(
            new SKRect(52, 378, 368, 500),
            "BITRATE -50",
            "Mbps",
            toolFill, toolHover,
            toolBorder, CyanHover,
            toolText, TextMuted,
            Active: false,
            () => _onAdjustBitrate(-50)));

        _buttons.Add(new ButtonHit(
            new SKRect(388, 378, 704, 500),
            "BITRATE +50",
            "Mbps",
            toolFill, toolHover,
            toolBorder, CyanHover,
            toolText, TextMuted,
            Active: false,
            () => _onAdjustBitrate(+50)));

        bool reproActive = snap.MotionReprojection != MotionReprojectionMode.Off;
        string reproState = snap.MotionReprojection switch
        {
            MotionReprojectionMode.Off => "OFF",
            MotionReprojectionMode.On => "ON",
            _ => "AUTO",
        };
        _buttons.Add(new ButtonHit(
            new SKRect(724, 378, 1228, 500),
            "MOTION REPROJECTION",
            reproState,
            reproActive ? cyanFill : toolFill,
            reproActive ? cyanHoverFill : toolHover,
            reproActive ? CyanBright : toolBorder,
            CyanHover,
            reproActive ? cyanLabel : toolText,
            reproActive ? CyanText : TextMuted,
            Active: reproActive,
            _onCycleMotionReprojection));

        // Row 2 (y = 524..646): VR Performance HUD, Export Logs, Disconnect
        _buttons.Add(new ButtonHit(
            new SKRect(52, 524, 430, 646),
            "VR PERFORMANCE HUD",
            snap.HudEnabled ? "ON" : "OFF",
            snap.HudEnabled ? cyanFill : toolFill,
            snap.HudEnabled ? cyanHoverFill : toolHover,
            snap.HudEnabled ? CyanBright : toolBorder,
            CyanHover,
            snap.HudEnabled ? cyanLabel : toolText,
            snap.HudEnabled ? CyanText : TextMuted,
            Active: snap.HudEnabled,
            _onToggleHud));

        _buttons.Add(new ButtonHit(
            new SKRect(451, 524, 829, 646),
            "EXPORT LOGS",
            "SAVE SESSION BUNDLE",
            magFill, magHoverFill,
            MagentaAccent, MagentaHover,
            magLabel, MagentaText,
            Active: false,
            _onExportLogs));

        _buttons.Add(new ButtonHit(
            new SKRect(850, 524, 1228, 646),
            "DISCONNECT",
            "RETURN TO STANDBY",
            dangerFill, dangerHoverFill,
            CrimsonBorder, CrimsonHover,
            dangerLabel, dangerSub,
            Active: false,
            _onDisconnect));
    }

    private void DrawFrame(in DashboardTelemetrySnapshot snap)
    {
        _canvas.Clear(SKColors.Transparent);

        // Outer chamfered cyberpunk frame (matches VrLobbyUi.kt)
        var outer = new SKRect(6, 6, Width - 6, Height - 6);
        DrawChamferPanel(outer, 24f, OuterTop, OuterBottom, CyanBright, 2.5f);

        // Signature magenta corner accent bars
        using (var accentBar = new SKPaint { Color = MagentaAccent, StrokeWidth = 4f, IsAntialias = true })
        {
            _canvas.DrawLine(34f, 8f, 118f, 8f, accentBar);
            _canvas.DrawLine(Width - 118f, Height - 8f, Width - 34f, Height - 8f, accentBar);
        }

        // Header card
        var headerRect = new SKRect(26, 22, Width - 26, 126);
        DrawChamferPanel(headerRect, 14f, HeaderTop, HeaderBottom, HeaderBorder, 2f);

        float titleX = 50f;
        if (_logoImage is not null)
        {
            var logoRect = new SKRect(44, 38, 116, 110);
            using var logoRr = new SKRoundRect(logoRect, 14f, 14f);
            _canvas.Save();
            _canvas.ClipRoundRect(logoRr, SKClipOperation.Intersect, true);
            _canvas.DrawImage(_logoImage, logoRect);
            _canvas.Restore();

            using var rimShader = SKShader.CreateLinearGradient(
                new SKPoint(logoRect.Left, logoRect.Top),
                new SKPoint(logoRect.Right, logoRect.Bottom),
                [CyanBright, MagentaAccent],
                null,
                SKShaderTileMode.Clamp);
            using var rimPaint = new SKPaint
            {
                Shader = rimShader,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 2.5f,
                IsAntialias = true,
            };
            _canvas.DrawRoundRect(logoRr, rimPaint);
            titleX = 136f;
        }

        using var primaryTextPaint = new SKPaint { Color = TextPrimary, IsAntialias = true };
        using var secondaryTextPaint = new SKPaint { Color = TextSecondary, IsAntialias = true };
        using var mutedTextPaint = new SKPaint { Color = TextMuted, IsAntialias = true };
        using var cyanTextPaint = new SKPaint { Color = CyanText, IsAntialias = true };
        using var magentaTextPaint = new SKPaint { Color = MagentaText, IsAntialias = true };
        using var amberTextPaint = new SKPaint { Color = AmberWarn, IsAntialias = true };

        _canvas.DrawText("PYROLINKVR", titleX, 72f, _titleFont, primaryTextPaint);

        // LINK vX.XX badge
        var badgeRect = new SKRect(titleX + 244f, 41f, titleX + 388f, 75f);
        using (var badgeFill = new SKPaint { Color = BadgeBg, IsAntialias = true })
        using (var badgeBorder = new SKPaint { Color = CyanBright, Style = SKPaintStyle.Stroke, StrokeWidth = 2f, IsAntialias = true })
        {
            _canvas.DrawRoundRect(badgeRect, 8f, 8f, badgeFill);
            _canvas.DrawRoundRect(badgeRect, 8f, 8f, badgeBorder);
        }
        DrawCenteredText(_versionBadge, badgeRect, _badgeFont, cyanTextPaint);

        // Subtitle + battery
        string sub = string.IsNullOrWhiteSpace(snap.HeadsetName)
            ? "STEAMVR QUICK CONTROLS"
            : $"{snap.HeadsetName.ToUpperInvariant()}  //  STEAMVR QUICK CONTROLS";
        if (snap.BatteryPercent is >= 0 and <= 100)
            sub += $"  ·  BAT {snap.BatteryPercent}%" + (snap.BatteryCharging ? " (CHG)" : "");
        _canvas.DrawText(sub, titleX, 105f, _subFont, mutedTextPaint);

        // Status pill (matches MainWindow.axaml StatusPill)
        var stateRect = new SKRect(956, 46, 1230, 102);
        var stateBorderCol = snap.IsStreaming ? CyanBright : PillBorder;
        var dotCol = snap.IsStreaming
            ? CyanText
            : (snap.StateText.Equals("Idle", StringComparison.OrdinalIgnoreCase) ||
               snap.StateText.Equals("Stopped", StringComparison.OrdinalIgnoreCase)
                ? StatusIdle
                : AmberWarn);
        using (var pillFill = new SKPaint { Color = PillBg, IsAntialias = true })
        using (var pillStroke = new SKPaint { Color = stateBorderCol, Style = SKPaintStyle.Stroke, StrokeWidth = 2f, IsAntialias = true })
        using (var dotPaint = new SKPaint { Color = dotCol, IsAntialias = true })
        {
            _canvas.DrawRoundRect(stateRect, 28f, 28f, pillFill);
            _canvas.DrawRoundRect(stateRect, 28f, 28f, pillStroke);
            _canvas.DrawCircle(stateRect.Left + 28f, stateRect.MidY, 7f, dotPaint);
        }
        var stateTextRect = new SKRect(stateRect.Left + 44f, stateRect.Top, stateRect.Right - 14f, stateRect.Bottom);
        DrawCenteredText(snap.StateText.ToUpperInvariant(), stateTextRect, _pillFont,
            snap.IsStreaming ? cyanTextPaint : secondaryTextPaint);

        // 4 Telemetry cards (alternating cyan/purple borders matching MainWindow.axaml)
        DrawStatCard(26, 146, 292, 152, "FRAME RATE",
            snap.IsStreaming ? string.Create(CultureInfo.InvariantCulture, $"{snap.Fps:F1} fps") : "-- fps",
            CyanBorderDim, cyanTextPaint, null, mutedTextPaint);

        string mbpsVal = snap.IsStreaming
            ? string.Create(CultureInfo.InvariantCulture, $"{snap.MeanMbps:F0} Mbps")
            : string.Create(CultureInfo.InvariantCulture, $"{snap.ConfiguredMbps:F0} Mbps");
        double baseAbr = snap.BaseAbrMbps > 0.0 ? snap.BaseAbrMbps : snap.ActiveAbrMbps;
        bool abrThrottled = snap.IsStreaming && baseAbr < snap.ConfiguredMbps - 5.0;
        bool motionTrimmed = snap.IsStreaming && !abrThrottled && snap.ActiveAbrMbps < snap.ConfiguredMbps - 5.0;
        string mbpsSub = abrThrottled
            ? string.Create(CultureInfo.InvariantCulture, $"CAP {snap.ConfiguredMbps:F0} · ABR {snap.ActiveAbrMbps:F0}")
            : motionTrimmed
                ? string.Create(CultureInfo.InvariantCulture, $"CAP {snap.ConfiguredMbps:F0} · MOT {snap.ActiveAbrMbps:F0}")
                : string.Create(CultureInfo.InvariantCulture, $"TARGET {snap.ConfiguredMbps:F0} Mbps");
        DrawStatCard(338, 146, 292, 152, "BITRATE", mbpsVal,
            PurpleBorder, magentaTextPaint, mbpsSub, mutedTextPaint);

        string encVal = snap.IsStreaming
            ? string.Create(CultureInfo.InvariantCulture, $"{snap.EncodeMs:F1} ms")
            : "-- ms";
        DrawStatCard(650, 146, 292, 152, snap.UsesGpuEncode ? "GPU ENCODE" : "CPU ENCODE", encVal,
            CyanBorderDim, snap.UsesGpuEncode ? primaryTextPaint : amberTextPaint, null, mutedTextPaint);

        string drvVal = snap.IsStreaming
            ? string.Create(CultureInfo.InvariantCulture, $"{snap.DriverMs:F1} ms")
            : "-- ms";
        DrawStatCard(962, 146, 292, 152, "DRIVER / CAP", drvVal,
            PurpleBorder, primaryTextPaint, null, mutedTextPaint);

        // Controls card
        var controlsRect = new SKRect(26, 318, Width - 26, 678);
        DrawChamferPanel(controlsRect, 16f, CardTop, CardBottom, CardBorder, 2f);
        _canvas.DrawText("// LIVE STREAM CONTROLS", 52f, 355f, _sectionFont, cyanTextPaint);

        const string tip = "TRIGGER: SELECT";
        using (var tipBlob = SKTextBlob.Create(tip, _cardSubFont))
        {
            if (tipBlob is not null)
                _canvas.DrawText(tipBlob, 1228f - tipBlob.Bounds.Width, 355f, mutedTextPaint);
        }

        // Control buttons
        for (int i = 0; i < _buttons.Count; i++)
        {
            var b = _buttons[i];
            bool hovered = (i == _hoveredIndex);
            using var fill = new SKPaint { Color = hovered ? b.HoverFill : b.Fill, IsAntialias = true };
            using var stroke = new SKPaint
            {
                Color = hovered ? b.HoverBorder : b.Border,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = (hovered || b.Active) ? 3f : 2f,
                IsAntialias = true,
            };
            _canvas.DrawRoundRect(b.Rect, 12f, 12f, fill);
            _canvas.DrawRoundRect(b.Rect, 12f, 12f, stroke);

            using var labelPaint = new SKPaint
            {
                Color = hovered ? TextPrimary : b.LabelColor,
                IsAntialias = true,
            };

            if (string.IsNullOrEmpty(b.SubLabel))
            {
                DrawCenteredText(b.Label, b.Rect, _btnLabelFont, labelPaint);
            }
            else
            {
                var topRect = new SKRect(b.Rect.Left, b.Rect.Top + 14f, b.Rect.Right, b.Rect.MidY + 8f);
                var botRect = new SKRect(b.Rect.Left, b.Rect.MidY + 4f, b.Rect.Right, b.Rect.Bottom - 14f);
                DrawCenteredText(b.Label, topRect, _btnLabelFont, labelPaint);
                using var subPaint = new SKPaint { Color = hovered ? TextPrimary : b.SubLabelColor, IsAntialias = true };
                DrawCenteredText(b.SubLabel, botRect, _btnSubFont, subPaint);
            }
        }

        // Footer feedback bar
        bool hasFeedback = !string.IsNullOrWhiteSpace(snap.FeedbackMessage);
        var footerRect = new SKRect(26, 698, Width - 26, 774);
        DrawChamferPanel(footerRect, 12f, FooterBg, OuterBottom, hasFeedback ? CyanBright : CardBorder, 2f);

        using (var footerDot = new SKPaint { Color = hasFeedback ? MagentaAccent : CyanText, IsAntialias = true })
        {
            _canvas.DrawCircle(56f, footerRect.MidY, 6f, footerDot);
        }

        string footerText = hasFeedback
            ? snap.FeedbackMessage!
            : "SYSTEM READY  //  Point laser and pull trigger to adjust live streaming settings";
        float footerY = footerRect.MidY - (_footerFont.Metrics.Ascent + _footerFont.Metrics.Descent) * 0.5f;
        _canvas.DrawText(footerText, 78f, footerY, _footerFont, hasFeedback ? primaryTextPaint : mutedTextPaint);
    }

    private void DrawChamferPanel(SKRect r, float cut, SKColor topColor, SKColor bottomColor, SKColor borderColor, float strokeWidth)
    {
        using var path = new SKPath();
        path.MoveTo(r.Left + cut, r.Top);
        path.LineTo(r.Right, r.Top);
        path.LineTo(r.Right, r.Bottom - cut);
        path.LineTo(r.Right - cut, r.Bottom);
        path.LineTo(r.Left, r.Bottom);
        path.LineTo(r.Left, r.Top + cut);
        path.Close();

        using var shader = SKShader.CreateLinearGradient(
            new SKPoint(r.Left, r.Top),
            new SKPoint(r.Left, r.Bottom),
            [topColor, bottomColor],
            null,
            SKShaderTileMode.Clamp);
        using var fill = new SKPaint { Shader = shader, IsAntialias = true };
        using var stroke = new SKPaint
        {
            Color = borderColor,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = strokeWidth,
            IsAntialias = true,
        };
        _canvas.DrawPath(path, fill);
        _canvas.DrawPath(path, stroke);
    }

    private void DrawStatCard(
        float x, float y, float w, float h,
        string label, string value,
        SKColor borderColor,
        SKPaint valuePaint,
        string? subtitle,
        SKPaint labelPaint)
    {
        var rect = new SKRect(x, y, x + w, y + h);
        DrawChamferPanel(rect, 12f, CardTop, CardBottom, borderColor, 2f);
        _canvas.DrawText(label, x + 22f, y + 36f, _cardLabelFont, labelPaint);
        _canvas.DrawText(value, x + 22f, y + 96f, _cardValFont, valuePaint);
        if (!string.IsNullOrEmpty(subtitle))
        {
            _canvas.DrawText(subtitle, x + 22f, y + 132f, _cardSubFont, labelPaint);
        }
    }

    private void DrawCenteredText(string text, SKRect rect, SKFont font, SKPaint paint)
    {
        float ty = rect.MidY - (font.Metrics.Ascent + font.Metrics.Descent) * 0.5f;
        using var blob = SKTextBlob.Create(text, font);
        if (blob is not null)
        {
            float tx = rect.MidX - blob.Bounds.Width * 0.5f - blob.Bounds.Left;
            _canvas.DrawText(blob, tx, ty, paint);
        }
        else
        {
            _canvas.DrawText(text, rect.Left + 16f, ty, font, paint);
        }
    }

    public void Dispose()
    {
        _logoImage?.Dispose();
        _titleFont.Dispose();
        _badgeFont.Dispose();
        _subFont.Dispose();
        _sectionFont.Dispose();
        _cardLabelFont.Dispose();
        _cardValFont.Dispose();
        _cardSubFont.Dispose();
        _btnLabelFont.Dispose();
        _btnSubFont.Dispose();
        _pillFont.Dispose();
        _footerFont.Dispose();
        if (!ReferenceEquals(_uiBoldTypeface, SKTypeface.Default)) _uiBoldTypeface.Dispose();
        if (!ReferenceEquals(_uiRegularTypeface, SKTypeface.Default)) _uiRegularTypeface.Dispose();
        if (!ReferenceEquals(_monoRegularTypeface, SKTypeface.Default)) _monoRegularTypeface.Dispose();
        if (!ReferenceEquals(_monoBoldTypeface, SKTypeface.Default)) _monoBoldTypeface.Dispose();
        _canvas.Dispose();
        _bitmap.Dispose();
    }
}
