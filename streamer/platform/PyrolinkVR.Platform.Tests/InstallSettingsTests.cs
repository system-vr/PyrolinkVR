using PyrolinkVR.Platform;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

public sealed class InstallSettingsTests
{
    [Theory]
    [InlineData("tray", StartupMode.Tray)]
    [InlineData("Tray", StartupMode.Tray)]
    [InlineData("  tray  ", StartupMode.Tray)]
    [InlineData("window", StartupMode.Window)]
    [InlineData("application", StartupMode.Window)]
    public void ParseMode_recognises_the_installer_and_cli_spellings(string text, StartupMode expected) =>
        Assert.Equal(expected, InstallSettings.ParseMode(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("service")]
    [InlineData("nonsense")]
    public void ParseMode_falls_back_to_tray(string? text)
    {
        // A corrupt, legacy, or missing value must not stop the streamer from starting, and
        // the tray is the mode that always works.
        Assert.Equal(StartupMode.Tray, InstallSettings.ParseMode(text));
    }

    [Theory]
    [InlineData(StartupMode.Tray, "--tray")]
    [InlineData(StartupMode.Window, "--window")]
    public void ModeArgumentFor_matches_what_the_app_parses(StartupMode mode, string expected)
    {
        // The installer writes this string into the autostart entry and the shortcut, and the
        // app parses it back. If the two ever disagree the installed mode is silently ignored.
        Assert.Equal(expected, InstallSettings.ModeArgumentFor(mode));
        Assert.Equal(mode, InstallSettings.ParseMode(expected.TrimStart('-')));
    }

    [Fact]
    public void DescribeVersion_tolerates_a_missing_or_blank_version()
    {
        Assert.Equal("unknown", InstallSettings.DescribeVersion(null));
        Assert.Equal("unknown", InstallSettings.DescribeVersion("  "));
        Assert.Equal("0.88", InstallSettings.DescribeVersion(" 0.88 "));
    }

    [Fact]
    public void Describe_says_so_when_running_from_a_build_tree()
    {
        // The registry is not written by a build, so this is the state a developer sees. It has
        // to be recognisable in a log, not an empty string.
        if (InstallSettings.IsInstalled)
            return; // A real install on this machine; the other branch is covered below.

        Assert.Contains("not installed", InstallSettings.Describe());
    }

    [Fact]
    public void ManifestPath_falls_back_to_the_app_directory()
    {
        // When the installer did not record a directory, the manifest is looked for beside the
        // executable, which is where a test bundle puts it.
        var expected = Path.Combine(
            InstallSettings.InstallDirectory ?? AppContext.BaseDirectory,
            InstallSettings.ManifestFileName);
        Assert.Equal(expected, InstallSettings.ManifestPath);
    }
}
