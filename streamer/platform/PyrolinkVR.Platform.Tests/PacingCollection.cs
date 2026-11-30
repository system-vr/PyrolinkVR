using Xunit;

namespace PyrolinkVR.Platform.Tests;

/// <summary>
/// Runs the pacing measurements on their own, with no other test host competing for CPU.
/// </summary>
/// <remarks>
/// <para>
/// These tests measure how closely a wait lands on its deadline, and the last stretch of that
/// wait is a spin on the CPU. A spin only finishes on time if the thread keeps running, so on a
/// saturated runner the measurement reports the host's scheduling latency rather than the
/// pacer's behaviour — observed at 18 ms median overshoot on a 4 ms wait while every core was
/// busy, against 0.00 ms when the machine is quiet.
/// </para>
/// <para>
/// Serializing the collection removes the contention the suite itself creates. It cannot remove
/// contention from elsewhere on the machine, which is why the assertions also gate on the
/// signal these tests exist for rather than on an absolute budget.
/// </para>
/// </remarks>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PacingCollection
{
    public const string Name = "Pacing";
}
