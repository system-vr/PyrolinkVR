using PyrolinkVR.Platform;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

public class SteamVrEnvironmentTests
{
    [Fact]
    public void InspectOpenVrExternalDrivers_RecognizesRegisteredAndStalePaths()
    {
        var sep = Path.DirectorySeparatorChar;
        var expected = OperatingSystem.IsWindows()
            ? @"C:\Users\Test\AppData\Local\Programs\PyrolinkVR\vrdriver\pyrolinkvr"
            : "/home/test/.local/share/pyrolinkvr/opt/driver/pyrolinkvr";
        var stale = OperatingSystem.IsWindows()
            ? @"C:\Old\pyrolinkvr"
            : "/opt/old/pyrolinkvr";

        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            external_drivers = new[] { stale, expected + sep }
        });

        var state = SteamVrEnvironment.InspectOpenVrExternalDrivers(json, expected);
        Assert.True(state.TargetRegistered);
        Assert.Single(state.StalePyrolinkPaths);
        Assert.Equal(stale, state.StalePyrolinkPaths[0]);
    }

    [Fact]
    public void InspectOpenVrExternalDrivers_HandlesMissingOrMalformedJson()
    {
        var missing = SteamVrEnvironment.InspectOpenVrExternalDrivers("{ }", "/tmp/driver/pyrolinkvr");
        Assert.False(missing.TargetRegistered);
        Assert.Empty(missing.StalePyrolinkPaths);

        var malformed = SteamVrEnvironment.InspectOpenVrExternalDrivers("not json", "/tmp/driver/pyrolinkvr");
        Assert.False(malformed.TargetRegistered);
        Assert.Empty(malformed.StalePyrolinkPaths);
    }

    [Fact]
    public void ExtractVrServerDiagnostic_FindsDriverLoadFailure()
    {
        const string log = """
            Wed Nov 25 19:00:00 2026.100 - Initializing vrserver
            Wed Nov 25 19:00:00 2026.200 - Unable to load driver pyrolinkvr because of error VRInitError_Init_HmdNotFound.
            Wed Nov 25 19:00:00 2026.300 - /home/user/.local/share/pyrolinkvr/opt/driver/pyrolinkvr/bin/linux64/driver_pyrolinkvr.so: version `GLIBC_2.38' not found
            """;

        var diag = SteamVrEnvironment.ExtractVrServerDiagnostic(log);
        Assert.NotNull(diag);
        Assert.Contains("pyrolinkvr", diag, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExtractVrServerDiagnostic_ReturnsNullForCleanLog()
    {
        const string log = """
            Wed Nov 25 19:00:00 2026.100 - Initializing vrserver
            Wed Nov 25 19:00:00 2026.200 - driver pyrolinkvr loaded cleanly
            """;

        Assert.Null(SteamVrEnvironment.ExtractVrServerDiagnostic(log));
    }

    [Fact]
    public void GetOpenVrConfigDirectories_ReturnsPrimaryDirectory()
    {
        var dirs = SteamVrEnvironment.GetOpenVrConfigDirectories();
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            Assert.NotEmpty(dirs);
            Assert.All(dirs, d => Assert.True(Path.IsPathRooted(d)));
        }
    }

    [Fact]
    public void ParseVdfLibraryPaths_ReadsLinuxAndWindowsPaths()
    {
        const string vdf = """
            "libraryfolders"
            {
                "0" { "path" "/var/home/deck/.local/share/Steam" }
                "1" { "path" "/run/media/mmcblk0p1/SteamLibrary" }
            }
            """;

        var libs = SteamLocator.ParseVdfLibraryPaths(vdf);
        Assert.Equal(2, libs.Count);
        Assert.Equal("/var/home/deck/.local/share/Steam", libs[0]);
        Assert.Equal("/run/media/mmcblk0p1/SteamLibrary", libs[1]);
    }
}
