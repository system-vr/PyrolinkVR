using Xunit;

namespace PyrolinkVR.Platform.Tests;

/// <summary>
/// Serialises tests that use the driver's named shared-memory slots.
/// </summary>
/// <remarks>
/// <c>Local\PyrolinkVR.Frame</c> and <c>Local\PyrolinkVR.Pose</c> are machine-wide kernel
/// objects with fixed names — the driver and streamer must agree on them, so a test cannot
/// invent a unique name per run. xUnit runs test classes in parallel by default, so two
/// classes touching the same slot race: one creates it while the other is asserting on its
/// contents. That produced an intermittent failure that passed in isolation, which is the
/// worst kind. Putting both classes in one collection makes them run sequentially.
/// </remarks>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class VrSharedChannelCollection
{
    public const string Name = "VR shared channels";
}