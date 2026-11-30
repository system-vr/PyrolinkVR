namespace PyrolinkVR.Encode;

/// <summary>
/// Packs and unpacks the 32-bit wire frame index carried in video datagram headers so every
/// frame stays distinct while embedding the 24-bit headset pose ID it was rendered for.
/// </summary>
public static class WireFrameIndex
{
    /// <summary>
    /// Packs a rendered pose ID and per-frame counter into the 32-bit wire frame index so consecutive
    /// frames always differ without ratcheting ahead of the pose sequence after startup or duplicate poses.
    /// </summary>
    public static uint NextWireFrameIndex(ulong poseId, uint frameCounter, ref ulong lastPoseId, ref uint dupIndex)
    {
        if (poseId == 0)
        {
            return 0x80000000u | ((frameCounter + 1) & 0x7FFFFFFFu);
        }

        if (poseId != lastPoseId)
        {
            lastPoseId = poseId;
            dupIndex = 0;
        }
        else
        {
            dupIndex = (dupIndex + 1) & 0x7Fu;
            if (dupIndex == 0) dupIndex = 1;
        }

        return ((dupIndex & 0x7Fu) << 24) | ((uint)poseId & 0x00FFFFFFu);
    }

    /// <summary>Extracts the 24-bit rendered pose ID from a packed wire frame index (0 if none).</summary>
    public static uint UnpackWirePoseId(uint wireFrameIndex)
        => (wireFrameIndex & 0x80000000u) != 0 ? 0u : (wireFrameIndex & 0x00FFFFFFu);
}
