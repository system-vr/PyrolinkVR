using Xunit;

namespace PyrolinkVR.Codec.Tests;

/// <summary>
/// Serializes the GPU benchmark tests against each other and against every other
/// collection in this assembly.
/// </summary>
/// <remarks>
/// <see cref="BenchmarkTests"/> holds a Vulkan device for seconds at a time. Run in
/// parallel with the unit tests, device creation competes for the same GPU and can fail
/// for reasons unrelated to the codec. Disabling parallelization for this collection
/// makes the benchmark's numbers meaningful and its failures attributable.
/// </remarks>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class BenchmarkCollection
{
    public const string Name = "Benchmark";
}
