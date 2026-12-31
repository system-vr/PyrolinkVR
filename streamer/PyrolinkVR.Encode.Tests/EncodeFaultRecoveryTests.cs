using PyrolinkVR.Codec;
using PyrolinkVR.Encode;
using Xunit;

namespace PyrolinkVR.Encode.Tests;

public sealed class EncodeFaultRecoveryTests
{
    [Theory]
    [InlineData(PyrowaveResult.ErrorOutOfDeviceMemory, true)]
    [InlineData(PyrowaveResult.ErrorGeneric, true)]
    [InlineData(PyrowaveResult.ErrorFailedExternalHandle, true)]
    [InlineData(PyrowaveResult.ErrorNoVulkan, false)]
    [InlineData(PyrowaveResult.ErrorInvalidArgument, false)]
    [InlineData(PyrowaveResult.ErrorOutOfHostMemory, false)]
    [InlineData(PyrowaveResult.ErrorNotImplemented, false)]
    [InlineData(PyrowaveResult.ErrorUnsupportedExternalHandle, false)]
    public void IsRecoverableEncodeFault_ClassifiesTransientVsFatalResults(
        PyrowaveResult result,
        bool expectedRecoverable)
    {
        var ex = new PyrowaveException(result, "test_encode");
        Assert.Equal(expectedRecoverable, BringUpStreamer.IsRecoverableEncodeFault(ex));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(6, true)]
    public void ShouldFaultAfterConsecutiveErrors_TripsAtThreshold(
        int consecutiveFaults,
        bool expectedFault)
    {
        Assert.Equal(expectedFault, BringUpStreamer.ShouldFaultAfterConsecutiveErrors(consecutiveFaults));
    }

    [Fact]
    public void HasVrServerExitedOrRestarted_DetectsExitAndSubSecondPidReplacement()
    {
        // Same PID still running -> false
        Assert.False(HostSessionService.HasVrServerExitedOrRestarted([1234], [1234]));
        // Empty current -> exited (true)
        Assert.True(HostSessionService.HasVrServerExitedOrRestarted([1234], []));
        // Sub-second restart: old PID 1234 replaced by new PID 5678 -> true
        Assert.True(HostSessionService.HasVrServerExitedOrRestarted([1234], [5678]));
        // Initial empty (started before vrserver) with new PID present -> false
        Assert.False(HostSessionService.HasVrServerExitedOrRestarted([], [5678]));
        // Initial empty and still empty -> true
        Assert.True(HostSessionService.HasVrServerExitedOrRestarted([], []));
    }

    [Fact]
    public void ShouldTriggerZeroVideoStartupWatchdog_TriggersOnlyOnActiveTrackingZeroFrameStall()
    {
        // Cold-boot stall: VR + continuous + 0 frames + >= 8s + active tracking -> recycle!
        Assert.True(HostSessionService.ShouldTriggerZeroVideoStartupWatchdog(
            isVr: true, continuous: true, framesSent: 0, elapsedSeconds: 8.1, trackingDatagramsSeen: 42, clientSilenceSeconds: 0.2));
        // Before 8s threshold -> wait
        Assert.False(HostSessionService.ShouldTriggerZeroVideoStartupWatchdog(
            isVr: true, continuous: true, framesSent: 0, elapsedSeconds: 7.5, trackingDatagramsSeen: 42, clientSilenceSeconds: 0.2));
        // Once at least one frame has been sent -> never trigger mid-session
        Assert.False(HostSessionService.ShouldTriggerZeroVideoStartupWatchdog(
            isVr: true, continuous: true, framesSent: 1, elapsedSeconds: 30.0, trackingDatagramsSeen: 500, clientSilenceSeconds: 0.1));
        // Headset silent or no tracking yet -> let normal silence watchdog handle it
        Assert.False(HostSessionService.ShouldTriggerZeroVideoStartupWatchdog(
            isVr: true, continuous: true, framesSent: 0, elapsedSeconds: 9.0, trackingDatagramsSeen: 0, clientSilenceSeconds: 0.1));
        Assert.False(HostSessionService.ShouldTriggerZeroVideoStartupWatchdog(
            isVr: true, continuous: true, framesSent: 0, elapsedSeconds: 9.0, trackingDatagramsSeen: 10, clientSilenceSeconds: 5.5));
        // Non-VR or non-continuous -> false
        Assert.False(HostSessionService.ShouldTriggerZeroVideoStartupWatchdog(
            isVr: false, continuous: true, framesSent: 0, elapsedSeconds: 12.0, trackingDatagramsSeen: 50, clientSilenceSeconds: 0.1));
        Assert.False(HostSessionService.ShouldTriggerZeroVideoStartupWatchdog(
            isVr: true, continuous: false, framesSent: 0, elapsedSeconds: 12.0, trackingDatagramsSeen: 50, clientSilenceSeconds: 0.1));
    }

    [Fact]
    public void ShouldRetryZeroCopyFenceImport_EnforcesCooldownAndAttemptCap()
    {
        const long freq = 10_000_000L;
        // First attempt always allowed
        Assert.True(BringUpStreamer.ShouldRetryZeroCopyFenceImport(0, 0, freq, tickFrequency: freq));
        // Too soon (200 ms < 500 ms) -> wait
        Assert.False(BringUpStreamer.ShouldRetryZeroCopyFenceImport(1, freq, freq + (freq / 5), tickFrequency: freq));
        // Cooldown elapsed (600 ms >= 500 ms) -> retry
        Assert.True(BringUpStreamer.ShouldRetryZeroCopyFenceImport(1, freq, freq + (freq * 6 / 10), tickFrequency: freq));
        // Exhausted max attempts -> stop retrying
        Assert.False(BringUpStreamer.ShouldRetryZeroCopyFenceImport(
            BringUpStreamer.MaxZeroCopyFenceAttempts, freq, freq * 10, tickFrequency: freq));
    }

    [Fact]
    public void ShouldResetSharedHandlesForRecovery_TriggersOnceAtThreshold()
    {
        Assert.False(BringUpStreamer.ShouldResetSharedHandlesForRecovery(BringUpStreamer.HwSharedCacheResetThreshold - 1));
        Assert.True(BringUpStreamer.ShouldResetSharedHandlesForRecovery(BringUpStreamer.HwSharedCacheResetThreshold));
        Assert.False(BringUpStreamer.ShouldResetSharedHandlesForRecovery(BringUpStreamer.HwSharedCacheResetThreshold + 1));
        Assert.True(BringUpStreamer.ShouldFaultAfterConsecutiveErrors(
            BringUpStreamer.MaxConsecutiveHwEncodeFaults, BringUpStreamer.MaxConsecutiveHwEncodeFaults));
    }
}
