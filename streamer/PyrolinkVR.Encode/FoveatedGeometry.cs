using System.Buffers.Binary;
using PyrolinkVR.Video;

namespace PyrolinkVR.Encode;

/// <summary>
/// Foveated streaming coded-extent sizing, bit-budget splitting, and 12-byte payload framing.
/// </summary>
public static class FoveatedGeometry
{
    public const int FoveatedViewHeaderSize = 12;

    private static int ScaleEven(double pixels) => Math.Max(2, (int)Math.Round(pixels) & ~1);

    /// <summary>
    /// Computes the even-aligned coded pixel dimensions for a foveated peripheral view from the
    /// eye extent and PeripheralScale.
    /// </summary>
    public static (int PeriphW, int PeriphH) ComputePeriphCodedExtent(int eyeWidth, int eyeHeight, ViewSplitSettings split)
    {
        var clamped = split.Clamped();
        return (ScaleEven(eyeWidth * clamped.PeripheralScale), ScaleEven(eyeHeight * clamped.PeripheralScale));
    }

    /// <summary>
    /// Computes the even-aligned coded pixel dimensions for a foveated focus view from the eye
    /// extent, active focus section fractions, and FocusMultiplier so pixel density stays constant
    /// when the focus box size changes.
    /// </summary>
    public static (int FocusW, int FocusH) ComputeFocusCodedExtent(int eyeWidth, int eyeHeight, ViewSplitSettings split)
    {
        var clamped = split.Clamped();
        return (
            ScaleEven(eyeWidth * clamped.FocusSectionX * clamped.EffectiveFocusMultiplier),
            ScaleEven(eyeHeight * clamped.FocusSectionY * clamped.EffectiveFocusMultiplier));
    }

    /// <summary>
    /// Computes per-eye peripheral and focus byte caps from their actual coded pixel counts
    /// while strictly respecting the total frame budget <paramref name="frameBudgetBytes"/>.
    /// </summary>
    public static (int PeriphCap, int FocusCap) ComputeFoveatedCaps(
        int frameBudgetBytes, int periphW, int periphH, int focusW, int focusH)
    {
        var codedPeriphNom = (long)Math.Ceiling((double)periphW * periphH * ViewBudget.PeripheralBpp / 8.0 * ViewBudget.EntropyFactor);
        var codedFocusNom = (long)Math.Ceiling((double)focusW * focusH * ViewBudget.FocusBpp / 8.0 * ViewBudget.EntropyFactor);
        var totalNom = Math.Max(1L, 2 * (codedPeriphNom + codedFocusNom));
        var periphCap = (int)Math.Max(4096, ((long)frameBudgetBytes * codedPeriphNom / totalNom) & ~3);
        var focusCap = (int)Math.Max(4096, ((long)frameBudgetBytes * codedFocusNom / totalNom) & ~3);
        return (periphCap, focusCap);
    }

    /// <summary>
    /// Fovea-first byte allocation: when ABR or motion scaling trims active <paramref name="frameBudgetBytes"/>
    /// below <paramref name="configuredBudgetBytes"/>, preserves the high-acuity focus view budget first
    /// (up to <paramref name="focusShareCeilingPercent"/>% of each eye's active budget) while peripheral
    /// views absorb the reduction down to a safe floor. At steady configured bitrate, splits proportionally
    /// so peripheral views are not starved below their visual comfort floor.
    /// </summary>
    public static (int PeriphCap, int FocusCap) ComputeFoveatedCapsFocusFirst(
        int frameBudgetBytes, int configuredBudgetBytes, int periphW, int periphH, int focusW, int focusH,
        int focusShareCeilingPercent = 58)
    {
        if (configuredBudgetBytes <= 0 || frameBudgetBytes >= configuredBudgetBytes)
            return ComputeFoveatedCaps(frameBudgetBytes, periphW, periphH, focusW, focusH);

        var ceilingPct = Math.Clamp(focusShareCeilingPercent, 50, 75);
        var (_, nomFocusCap) = ComputeFoveatedCaps(configuredBudgetBytes, periphW, periphH, focusW, focusH);
        var perEyeBudget = Math.Max(8192L, frameBudgetBytes / 2L);
        var focusShareCeiling = Math.Max(4096L, ((perEyeBudget * ceilingPct / 100L) & ~3L));
        var maxFocusLeavingPeriphFloor = Math.Max(4096L, ((perEyeBudget - 4096L) & ~3L));
        var focusCap = (int)Math.Clamp(nomFocusCap, 4096L, Math.Min(focusShareCeiling, maxFocusLeavingPeriphFloor));
        var periphCap = (int)Math.Max(4096L, ((perEyeBudget - focusCap) & ~3L));
        return (periphCap, focusCap);
    }

    public const ushort CodedHeightChroma444Flag = 0x8000;
    public const ushort CodedHeightSkipFlag = 0x4000;
    public const ushort CodedHeightMask = 0x3FFF;

    public static ushort DecodeCodedHeight(ushort rawCodedHeight, out bool chroma444) =>
        DecodeCodedHeight(rawCodedHeight, out chroma444, out _);

    public static ushort DecodeCodedHeight(ushort rawCodedHeight, out bool chroma444, out bool skip)
    {
        chroma444 = (rawCodedHeight & CodedHeightChroma444Flag) != 0;
        skip = (rawCodedHeight & CodedHeightSkipFlag) != 0;
        return (ushort)(rawCodedHeight & CodedHeightMask);
    }

    public static void WriteFoveatedHeader(
        Span<byte> destination,
        ushort offsetX,
        ushort offsetY,
        ushort width,
        ushort height,
        ushort codedWidth,
        ushort codedHeight,
        bool chroma444 = false,
        bool skip = false)
    {
        var effCodedH = (ushort)(((codedHeight == 0 ? height : codedHeight) & CodedHeightMask)
            | (chroma444 ? CodedHeightChroma444Flag : 0)
            | (skip ? CodedHeightSkipFlag : 0));
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(0, 2), offsetX);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(2, 2), offsetY);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(4, 2), width);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(6, 2), height);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(8, 2), codedWidth == 0 ? width : codedWidth);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(10, 2), effCodedH);
    }

    public static void EnsureFoveatedPayloadCapacity(
        ref byte[]? buffer,
        int minBytes,
        ushort offsetX,
        ushort offsetY,
        ushort width,
        ushort height,
        ushort codedWidth = 0,
        ushort codedHeight = 0,
        bool chroma444 = false,
        bool skip = false)
    {
        if (buffer is null || buffer.Length < minBytes)
            buffer = new byte[minBytes];
        WriteFoveatedHeader(buffer.AsSpan(0, FoveatedViewHeaderSize), offsetX, offsetY, width, height, codedWidth, codedHeight, chroma444, skip);
    }

    public static void EnsureFoveatedPayloadBuffer(
        ref byte[]? buffer,
        ushort offsetX,
        ushort offsetY,
        ushort width,
        ushort height,
        ReadOnlySpan<byte> encodedBytes,
        out int length,
        ushort codedWidth = 0,
        ushort codedHeight = 0,
        bool chroma444 = false)
    {
        length = FoveatedViewHeaderSize + encodedBytes.Length;
        if (buffer is null || buffer.Length < length)
            buffer = new byte[length];
        WriteFoveatedHeader(buffer.AsSpan(0, FoveatedViewHeaderSize), offsetX, offsetY, width, height, codedWidth, codedHeight, chroma444);
        encodedBytes.CopyTo(buffer.AsSpan(FoveatedViewHeaderSize));
    }

    public static byte[] BuildFoveatedPayload(
        ushort offsetX,
        ushort offsetY,
        ushort width,
        ushort height,
        ReadOnlySpan<byte> encodedBytes,
        ushort codedWidth = 0,
        ushort codedHeight = 0)
    {
        var result = new byte[FoveatedViewHeaderSize + encodedBytes.Length];
        WriteFoveatedHeader(result.AsSpan(0, FoveatedViewHeaderSize), offsetX, offsetY, width, height, codedWidth, codedHeight);
        encodedBytes.CopyTo(result.AsSpan(FoveatedViewHeaderSize));
        return result;
    }
}