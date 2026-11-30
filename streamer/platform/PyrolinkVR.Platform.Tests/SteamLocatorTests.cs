using PyrolinkVR.Platform;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

/// <summary>
/// Steam records its install directory differently on every platform. That lookup used to
/// live in the shared encode assembly, which meant it carried a registry dependency and
/// could not be built for Linux at all.
/// </summary>
public class SteamLocatorTests
{
    [Fact]
    public void FindRootCandidates_ReturnsSomethingOnEverySupportedPlatform()
    {
        // A platform with no candidates at all would silently report "no games installed",
        // which is indistinguishable from a machine that genuinely has none.
        var candidates = SteamLocator.FindRootCandidates();
        Assert.NotEmpty(candidates);
    }

    [Fact]
    public void FindRootCandidates_AreAbsolutePaths()
    {
        // A relative candidate would resolve against the working directory, which for a
        // service is System32, so it would never match a real Steam install.
        foreach (var candidate in SteamLocator.FindRootCandidates())
            Assert.True(Path.IsPathRooted(candidate), $"not absolute: {candidate}");
    }

    [Fact]
    public void FindRootCandidates_AreDistinct()
    {
        var candidates = SteamLocator.FindRootCandidates();
        Assert.Equal(candidates.Count, candidates.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void FindRoots_OnlyReturnsDirectoriesThatExist()
    {
        // Candidates are filtered on existence so a stale registry value or a leftover
        // directory does not turn into a phantom library.
        foreach (var root in SteamLocator.FindRoots())
            Assert.True(Directory.Exists(root), $"reported a root that does not exist: {root}");
    }

    [Fact]
    public void FindRoots_IsASubsetOfTheCandidates()
    {
        var candidates = SteamLocator.FindRootCandidates();
        foreach (var root in SteamLocator.FindRoots())
            Assert.Contains(root, candidates);
    }
}
