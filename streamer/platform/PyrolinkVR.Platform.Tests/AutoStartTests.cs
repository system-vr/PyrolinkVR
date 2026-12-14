using PyrolinkVR.Platform;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

/// <summary>
/// The streamer has to be running to accept a headset connection, so the default install
/// leaves it resident and starts it at login. These cover the login-start toggle and the
/// path redirection a service needs to share the interactive user's state.
/// </summary>
public class AutoStartTests
{
    [Fact]
    public void SetEnabled_RoundTripsThroughTheLoginStartEntry()
    {
        // The tray menu's checkbox reads the state back rather than trusting its own click,
        // so a failed write has to be visible as a state that did not change.
        var wasEnabled = AutoStart.IsEnabled();
        try
        {
            var error = AutoStart.SetEnabled(true, @"C:\Program Files\PyrolinkVR\PyrolinkVR.exe", "--tray");
            Assert.Null(error);
            Assert.True(AutoStart.IsEnabled());

            error = AutoStart.SetEnabled(false);
            Assert.Null(error);
            Assert.False(AutoStart.IsEnabled());
        }
        finally
        {
            AutoStart.SetEnabled(wasEnabled);
        }
    }

    [Fact]
    public void DescribeCommand_QuotesAPathWithSpaces()
    {
        // The login-start entry is a command line, so an unquoted path with spaces would be
        // split into a program that does not exist and arguments that make no sense.
        var described = AutoStart.DescribeCommand(@"C:\Program Files\PyrolinkVR\PyrolinkVR.exe", "--tray");
        Assert.Contains("\"C:\\Program Files\\PyrolinkVR\\PyrolinkVR.exe\"", described);
        Assert.Contains("--tray", described);
    }

    [Fact]
    public void DescribeCommand_OmitsEmptyArguments()
    {
        var described = AutoStart.DescribeCommand(@"C:\PyrolinkVR\PyrolinkVR.exe", null);
        Assert.Equal("\"C:\\PyrolinkVR\\PyrolinkVR.exe\"", described);
    }
}

/// <summary>
/// A service resolves the local application data folder to the system profile, so it would
/// read different pairing keys and profiles from the tray app and look like a second
/// installation. <see cref="AppPaths.OverrideRoot"/> is how a host points both at one place.
/// </summary>
[Collection("Console")]
public class AppPathsTests
{
    [Fact]
    public void OverrideRoot_RedirectsEveryPath()
    {
        var root = Path.Combine(Path.GetTempPath(), $"pvr-paths-{Guid.NewGuid():N}");
        var original = AppPaths.StateDirectory;
        try
        {
            AppPaths.OverrideRoot(root);
            Assert.Equal(root, AppPaths.StateDirectory);
            Assert.Equal(Path.Combine(root, "logs"), AppPaths.LogDirectory);
            Assert.Equal(root, AppPaths.LockDirectory);
        }
        finally
        {
            AppPaths.OverrideRoot(null);
            Assert.Equal(original, AppPaths.StateDirectory);
        }
    }

    [Fact]
    public void OverrideRoot_RejectsARelativePath()
    {
        // A relative root would resolve against the working directory, which for a service is
        // System32, so the mistake has to be loud rather than silently writing somewhere odd.
        Assert.Throws<ArgumentException>(() => AppPaths.OverrideRoot("relative/path"));
    }

    [Fact]
    public void StateDirectory_IsAbsoluteAndNamedForTheProduct()
    {
        var state = AppPaths.StateDirectory;
        Assert.True(Path.IsPathRooted(state));
        Assert.EndsWith("PyrolinkVR", state, StringComparison.Ordinal);
    }
}
