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
    public void TryParseVrServerTimestamp_ReadsTheSteamVrLinePrefix()
    {
        Assert.True(SteamVrEnvironment.TryParseVrServerTimestamp(
            "Wed Nov 25 19:00:00 2026.100 - Initializing vrserver", out var ts));
        Assert.Equal(new DateTime(2026, 11, 25, 19, 0, 0, 100), ts);
    }

    [Fact]
    public void TryParseVrServerTimestamp_ReadsTheYearBeforeTheTime()
    {
        // Current SteamVR writes the year before the time. Getting this wrong makes every
        // line unparseable, so the whole vrserver.txt is silently dropped from the bundle.
        Assert.True(SteamVrEnvironment.TryParseVrServerTimestamp(
            "Wed Dec 02 2026 12:20:43.887 [Info] - [vrserver] Graceful exit", out var ts));
        Assert.Equal(new DateTime(2026, 12, 2, 12, 20, 43, 887), ts);
    }

    [Fact]
    public void TryParseVrServerTimestamp_ReadsTheYearBeforeTheTimeWithASpacePaddedDay()
    {
        Assert.True(SteamVrEnvironment.TryParseVrServerTimestamp(
            "Thu Nov  5 2026 09:01:02.250 [Info] - driver loaded", out var ts));
        Assert.Equal(new DateTime(2026, 11, 5, 9, 1, 2, 250), ts);
    }

    [Fact]
    public void TryParseVrServerTimestamp_HandlesASpacePaddedDayOfMonth()
    {
        // SteamVR pads single-digit days with a space, so the prefix is not fixed width.
        Assert.True(SteamVrEnvironment.TryParseVrServerTimestamp(
            "Thu Nov  5 09:01:02 2026.250 - driver loaded", out var ts));
        Assert.Equal(new DateTime(2026, 11, 5, 9, 1, 2, 250), ts);
    }

    [Fact]
    public void TryParseVrServerTimestamp_RejectsLinesWithoutATimestamp()
    {
        Assert.False(SteamVrEnvironment.TryParseVrServerTimestamp("not a timestamp", out _));
        Assert.False(SteamVrEnvironment.TryParseVrServerTimestamp("", out _));
        Assert.False(SteamVrEnvironment.TryParseVrServerTimestamp(null, out _));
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

    [Theory]
    [InlineData(@"C:\Program Files\OpenXR-Toolkit\XR_APILAYER_NOVENDOR_toolkit.json", true)]
    [InlineData(@"C:\Program Files\OpenXR-Quad-Views-Foveated\openxr-api-layer.json", true)]
    [InlineData(@"C:\Program Files\Pimax\eye_trackers_layer.json", true)]
    [InlineData(@"C:\Program Files\Steam\steamapps\common\SteamVR\steamvr_layer.json", false)]
    [InlineData("", false)]
    public void IsKnownConflictingOpenXrLayer_FlagsToolkitAndQuadViews(string manifestPath, bool expectedConflict)
    {
        Assert.Equal(expectedConflict, SteamVrEnvironment.IsKnownConflictingOpenXrLayer(manifestPath));
    }

    [Fact]
    public void EnumerateEnabledOpenXrApiLayers_DoesNotThrow()
    {
        var layers = SteamVrEnvironment.EnumerateEnabledOpenXrApiLayers();
        Assert.NotNull(layers);
    }

    [Theory]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\SteamVR\steamxr_win64.json", true, "SteamVR")]
    [InlineData(@"C:\Program Files\Oculus\Support\oculus-runtime\oculus_openxr_64.json", false, "Meta / Oculus Link")]
    [InlineData(@"C:\Program Files\Virtual Desktop Streamer\OpenXR\vdxr_win64.json", false, "Virtual Desktop (VDXR)")]
    [InlineData(null, false, "None / Unset")]
    public void ClassifyOpenXrRuntime_IdentifiesSteamVrVsOtherRuntimes(
        string? path, bool expectedIsSteamVr, string expectedFriendly)
    {
        var status = SteamVrEnvironment.ClassifyOpenXrRuntime(path);
        Assert.Equal(expectedIsSteamVr, status.IsSteamVr);
        Assert.Equal(expectedFriendly, status.FriendlyName);
    }

    [Fact]
    public void FindStaleWindowsOpenXrLayerValues_PrunesOnlyStalePyrolinkEntries()
    {
        const string expected = @"C:\Portable\PyrolinkVR\vrdriver\pyrolinkvr\bin\win64\pyrolinkvr_openxr_layer.json";
        var existing = new[]
        {
            @"C:\Old\PyrolinkVR\vrdriver\pyrolinkvr\bin\win64\pyrolinkvr_openxr_layer.json",
            "pyrolinkvr_openxr_layer.json",
            expected.ToLowerInvariant(),
            @"C:\Program Files\OpenXR-Toolkit\XR_APILAYER_NOVENDOR_toolkit.json",
        };

        var stale = SteamVrEnvironment.FindStaleWindowsOpenXrLayerValues(existing, expected);
        Assert.Equal(2, stale.Count);
        Assert.Contains(existing[0], stale);
        Assert.Contains(existing[1], stale);
        Assert.DoesNotContain(existing[2], stale);
        Assert.DoesNotContain(existing[3], stale);
    }

    [Fact]
    public void BuildLinuxOpenXrLayerManifestJson_DeclaresHandTrackingExtension()
    {
        var json = SteamVrEnvironment.BuildLinuxOpenXrLayerManifestJson("/opt/pyrolinkvr/libpyrolinkvr_openxr_layer.so");
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var exts = doc.RootElement.GetProperty("api_layer").GetProperty("instance_extensions");
        var names = new List<string>();
        foreach (var e in exts.EnumerateArray())
            names.Add(e.GetProperty("name").GetString() ?? string.Empty);
        Assert.Contains("XR_EXT_eye_gaze_interaction", names);
        Assert.Contains("XR_FB_eye_tracking_social", names);
        Assert.Contains("XR_EXT_hand_tracking", names);
    }
}
