using Xunit;

namespace PyrolinkVR.Encode.Tests;

/// <summary>
/// Serialises tests that drive the native codec.
/// </summary>
/// <remarks>
/// <c>pyrowave.h</c> states that the encoder entry points are not thread safe and that the
/// application must synchronise them. xUnit runs test classes in parallel by default, so two
/// classes encoding at once race inside the codec: the loser's frame comes back empty and the
/// decode reads an all-zero plane. That surfaced as an intermittent
/// <c>CroppedEncodeTests</c> failure that passed in isolation, which is the worst kind.
/// Putting every class that touches the codec in one collection makes them run sequentially.
/// </remarks>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class NativeCodecCollection
{
    public const string Name = "Native codec";
}
