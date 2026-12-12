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
}
