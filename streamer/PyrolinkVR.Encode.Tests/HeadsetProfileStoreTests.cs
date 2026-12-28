using PyrolinkVR.Platform;
using PyrolinkVR.Encode;
using PyrolinkVR.Protocol;
using PyrolinkVR.Video;
using Xunit;

namespace PyrolinkVR.BringUp.Tests;

public class HeadsetProfileStoreTests
{
    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "PyrolinkVR_ProfilesTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string RepoDefaultProfilesPath()
    {
        // Locate the distributed GUI JSON directly from the test assembly or repo root so changes are pinned.
        var candidate = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..", "PyrolinkVR.Streamer.Gui", HeadsetProfileStore.DefaultFileName));
        Assert.True(File.Exists(candidate), $"Missing distributed default profiles file: {candidate}");
        return candidate;
    }

    [Fact]
    public void Distributed_default_profiles_load_read_only_with_exact_PlayForDreamMR_settings()
    {
        var tempDir = CreateTempDir();
        try
        {
            var defaultPath = Path.Combine(tempDir, HeadsetProfileStore.DefaultFileName);
            var customPath = Path.Combine(tempDir, HeadsetProfileStore.CustomFileName);
            File.Copy(RepoDefaultProfilesPath(), defaultPath);
            File.SetAttributes(defaultPath, FileAttributes.ReadOnly);

            var store = new HeadsetProfileStore(defaultPath, customPath);
            var pfdHint = new ClientDeviceHint(
                ControllerFamily.PlayForDreamMR,
                false,
                "Play For Dream",
                "PFDM MR",
                "pfdm",
                "YVR",
                "/interaction_profiles/yvr/touch_controller");

            var resolved = store.ResolveForHeadset(pfdHint, out var detectedKey);
            Assert.Equal("PlayForDreamMR", detectedKey);
            Assert.Equal("PlayForDreamMR", resolved.ProfileKey);
            Assert.Equal(HeadsetProfileSource.DistributedDefault, resolved.Source);
            Assert.True(resolved.HasDistributedDefault);
            Assert.False(resolved.HasCustomOverride);
            Assert.True(resolved.MatchedExactKey);

            var s = resolved.Settings;
            Assert.True(s.VrMode);
            Assert.InRange(s.BitrateMbps, 1, 2000);
            Assert.InRange(s.TargetFps, 0, 240);
            Assert.InRange(s.PeripheralMultiplier, 0.05, 1.0);
            Assert.InRange(s.FocusMultiplier, 0.1, 2.0);
            Assert.InRange(s.HorizontalFocusSection, 0.05, 1.0);
            Assert.InRange(s.VerticalFocusSection, 0.05, 1.0);
            Assert.Null(s.AudioOutputDeviceId);
            Assert.False(s.AutoApprovePairing);

            var opts = s.ToStreamerOptions();
            Assert.Equal(s.BitrateMbps, opts.BitrateMbps);
            Assert.Equal(s.Chroma444, opts.Chroma444);
            Assert.Equal(s.FoveatedStreaming, opts.FoveatedStreaming);
            Assert.Equal(s.PeripheralMultiplier, opts.EffectiveViewSplit.PeripheralScale, 3);
            Assert.Equal(s.HorizontalFocusSection, opts.EffectiveViewSplit.FocusSectionX, 3);
            Assert.Equal(s.VerticalFocusSection, opts.EffectiveViewSplit.FocusSectionY, 3);
        }
        finally
        {
            var defCopy = Path.Combine(tempDir, HeadsetProfileStore.DefaultFileName);
            if (File.Exists(defCopy)) File.SetAttributes(defCopy, FileAttributes.Normal);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Custom_override_takes_precedence_in_separate_json_and_resets_to_distributed_default()
    {
        var tempDir = CreateTempDir();
        try
        {
            var defaultPath = Path.Combine(tempDir, HeadsetProfileStore.DefaultFileName);
            var customPath = Path.Combine(tempDir, HeadsetProfileStore.CustomFileName);
            File.Copy(RepoDefaultProfilesPath(), defaultPath);
            File.SetAttributes(defaultPath, FileAttributes.ReadOnly);
            var originalDefaultText = File.ReadAllText(defaultPath);

            var store = new HeadsetProfileStore(defaultPath, customPath);
            var pfdHint = new ClientDeviceHint(
                ControllerFamily.PlayForDreamMR, false, "Play For Dream", "PFDM MR", "pfdm", "YVR", "/interaction_profiles/yvr/touch_controller");
            var questHint = new ClientDeviceHint(
                ControllerFamily.Quest3, false, "Meta", "Quest 3", "eureka", "Oculus", "/interaction_profiles/oculus/touch_controller");

            var customPfd = store.ResolveForHeadset(pfdHint, out _).Settings with
            {
                BitrateMbps = 950,
                HudOverlay = true,
            };
            store.SaveCustomProfile("PlayForDreamMR", customPfd);
            Assert.True(File.Exists(customPath));
            Assert.Equal(originalDefaultText, File.ReadAllText(defaultPath));

            // Reload from disk to verify persistence and isolation between headsets.
            var reloaded = new HeadsetProfileStore(defaultPath, customPath);
            var pfdResolved = reloaded.ResolveForHeadset(pfdHint, out _);
            Assert.Equal(HeadsetProfileSource.CustomOverride, pfdResolved.Source);
            Assert.Equal(950, pfdResolved.Settings.BitrateMbps);
            Assert.True(pfdResolved.Settings.HudOverlay);

            var questResolved = reloaded.ResolveForHeadset(questHint, out _);
            Assert.Equal(HeadsetProfileSource.DistributedDefault, questResolved.Source);
            Assert.Equal(store.ResolveByKey("Quest3").Settings.BitrateMbps, questResolved.Settings.BitrateMbps);

            // The Quest 3 must be untouched by the Play For Dream MR override, so every
            // setting has to match the distributed profile rather than just the bitrate.
            Assert.True(questResolved.Settings.ValueEquals(store.ResolveByKey("Quest3").Settings));

            // Reset restores the distributed Play For Dream MR default without editing the default file.
            Assert.True(reloaded.ResetCustomProfile("PlayForDreamMR"));
            var resetResolved = reloaded.ResolveForHeadset(pfdHint, out _);
            Assert.Equal(HeadsetProfileSource.DistributedDefault, resetResolved.Source);
            var freshStore = new HeadsetProfileStore(defaultPath, Path.Combine(tempDir, "fresh.json"));
            var expectedDefault = freshStore.ResolveByKey("PlayForDreamMR").Settings;
            Assert.True(resetResolved.Settings.ValueEquals(expectedDefault));

            // Creating and deleting a user-only custom profile works cleanly.
            reloaded.SaveCustomProfile("Sim Racing", customPfd with { BitrateMbps = 1200 });
            var customOnly = reloaded.ResolveByKey("Sim Racing");
            Assert.Equal(HeadsetProfileSource.CustomProfile, customOnly.Source);
            Assert.False(customOnly.HasDistributedDefault);
            Assert.Equal(1200, customOnly.Settings.BitrateMbps);

            Assert.True(reloaded.ResetCustomProfile("Sim Racing"));
            Assert.False(reloaded.HasCustomOverride("Sim Racing"));
        }
        finally
        {
            var defCopy = Path.Combine(tempDir, HeadsetProfileStore.DefaultFileName);
            if (File.Exists(defCopy)) File.SetAttributes(defCopy, FileAttributes.Normal);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Unknown_headset_falls_back_to_default_profile()
    {
        var tempDir = CreateTempDir();
        try
        {
            var defaultPath = Path.Combine(tempDir, HeadsetProfileStore.DefaultFileName);
            var customPath = Path.Combine(tempDir, HeadsetProfileStore.CustomFileName);
            File.Copy(RepoDefaultProfilesPath(), defaultPath);

            var store = new HeadsetProfileStore(defaultPath, customPath);
            var unknown = new ClientDeviceHint(
                ControllerFamily.Generic, false, "Acme", "HeadsetX", "hx", "OpenXR", "/interaction_profiles/khr/simple_controller");

            var resolved = store.ResolveForHeadset(unknown, out var key);
            Assert.Equal("HeadsetX", key);
            Assert.Equal("Default", resolved.ProfileKey);
            Assert.False(resolved.MatchedExactKey);
            Assert.Equal(HeadsetProfileSource.DistributedDefault, resolved.Source);
            Assert.Equal(store.ResolveByKey(HeadsetProfileStore.DefaultKey).Settings.BitrateMbps, resolved.Settings.BitrateMbps);

            // Every distributed default profile leaves audio output and mic target null so the UI
            // binds cleanly to index 0 instead of falsely flagging the profile as Modified*.
            foreach (var profileKey in store.GetProfileKeys())
            {
                var p = store.ResolveByKey(profileKey);
                Assert.Null(p.Settings.AudioOutputDeviceId);
                Assert.Null(p.Settings.MicTargetDeviceId);
                Assert.True(p.Settings.ValueEquals(p.Settings with { }));
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void GlobalStreamerSettingsStore_persists_LogLevel_independently_from_profiles()
    {
        var tempDir = CreateTempDir();
        try
        {
            var settingsPath = Path.Combine(tempDir, GlobalStreamerSettingsStore.FileName);
            var store = new GlobalStreamerSettingsStore(settingsPath);
            Assert.Equal(StreamerLogLevel.Info, store.Load().LogLevel);

            store.Save(new GlobalStreamerSettings { LogLevel = StreamerLogLevel.Debug });

            var reloaded = new GlobalStreamerSettingsStore(settingsPath);
            Assert.Equal(StreamerLogLevel.Debug, reloaded.Load().LogLevel);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void HostSessionService_SetLogLevel_persists_global_state_and_handles_live_commands()
    {
        using var service = new HostSessionService();
        Assert.Equal(StreamerLogLevel.Info, service.LogLevel);
        service.SetLogLevel(StreamerLogLevel.Debug);
        Assert.Equal(StreamerLogLevel.Debug, service.LogLevel);
        service.ApplyLiveCommand("log info", out _);
        Assert.Equal(StreamerLogLevel.Info, service.LogLevel);
    }

    [Fact]
    public void GlobalStreamerSettings_defaults_keep_collection_on_and_zipping_off()
    {
        var settings = GlobalStreamerSettings.Default;
        Assert.True(settings.AutoCollectSessionLogs);
        Assert.False(settings.AutoZipSessionLogs);
        Assert.True(settings.RedactSessionLogs);
        Assert.Equal(20, settings.SessionLogRetentionCount);
        Assert.Equal(200, settings.SessionLogRetentionMb);
        Assert.Equal(512, settings.ClientLogMaxKb);
    }

    [Fact]
    public void GlobalStreamerSettings_projects_onto_collector_options()
    {
        var settings = new GlobalStreamerSettings
        {
            AutoZipSessionLogs = true,
            RedactSessionLogs = false,
            SessionLogRetentionCount = 7,
            SessionLogRetentionMb = 3,
            ClientLogMaxKb = 64,
        };

        var options = settings.ToCollectorOptions("0.95");

        Assert.True(options.AutoZip);
        Assert.False(options.Redact);
        Assert.Equal(7, options.RetentionCount);
        Assert.Equal(3L * 1024 * 1024, options.RetentionBytes);
        Assert.Equal(64 * 1024, options.ClientLogMaxBytes);
        Assert.Equal("0.95", options.StreamerVersion);
    }

    [Fact]
    public void GlobalStreamerSettings_clamps_a_zero_retention_to_something_usable()
    {
        // A zero here would otherwise mean "delete everything", including the bundle that
        // was just written.
        var options = new GlobalStreamerSettings
        {
            SessionLogRetentionMb = 0,
            ClientLogMaxKb = 0,
        }.ToCollectorOptions();

        Assert.True(options.RetentionBytes > 0);
        Assert.True(options.ClientLogMaxBytes > 0);
    }

    [Fact]
    public void HostSessionService_snapshot_returns_null_when_no_session_is_running()
    {
        using var service = new HostSessionService();
        Assert.Null(service.CaptureSessionLogSnapshot());
    }

    [Fact]
    public void HostSessionService_exposes_the_collector_for_listing()
    {
        using var service = new HostSessionService();
        Assert.NotNull(service.SessionLogs);
        Assert.Same(service.SessionLogs, service.SessionLogs);
        Assert.NotNull(service.SessionLogs.SessionsDirectory);
    }

    [Fact]
    public void HostSessionService_keeps_the_collector_when_settings_change()
    {
        using var service = new HostSessionService();
        var before = service.SessionLogs;

        service.GlobalSettings = new GlobalStreamerSettings { AutoZipSessionLogs = true };

        // Swapping the collector would drop the active session id, so a session in
        // progress would never get its bundle.
        Assert.Same(before, service.SessionLogs);
    }

    [Fact]
    public void HostSessionService_keeps_the_active_session_when_settings_change()
    {
        using var service = new HostSessionService();
        var collector = service.SessionLogs;
        var id = collector.BeginSession("s1");

        service.GlobalSettings = new GlobalStreamerSettings { AutoZipSessionLogs = true };

        Assert.Equal(id, service.SessionLogs.ActiveSessionId);
    }

    [Fact]
    public void HostSessionStatus_and_FormatSourceLabel_preserve_resolved_profile_key()
    {
        var status = new HostSessionStatus(
            HostSessionState.Streaming,
            "Streaming",
            ResolvedProfileKey: "PlayForDreamMR");
        Assert.Equal("PlayForDreamMR", status.ResolvedProfileKey);
        Assert.Equal("Distributed Default", HeadsetProfileStore.FormatSourceLabel(HeadsetProfileSource.DistributedDefault));
        Assert.Equal("Custom Override", HeadsetProfileStore.FormatSourceLabel(HeadsetProfileSource.CustomOverride));
        Assert.Equal("Custom Profile", HeadsetProfileStore.FormatSourceLabel(HeadsetProfileSource.CustomProfile));
    }

    [Fact]
    public void ComputeAdjustedNetworkRttMs_excludes_pc_game_render_spikes()
    {
        var menuNetRtt = StreamerScheduling.ComputeAdjustedNetworkRttMs(feedbackRttMs: 25.5, pcRenderPlusEncodeMs: 2.9);
        var gameNetRtt = StreamerScheduling.ComputeAdjustedNetworkRttMs(feedbackRttMs: 34.5, pcRenderPlusEncodeMs: 12.1);
        Assert.InRange(Math.Abs(gameNetRtt - menuNetRtt), 0.0, 0.5);

        var congestedNetRtt = StreamerScheduling.ComputeAdjustedNetworkRttMs(feedbackRttMs: 52.0, pcRenderPlusEncodeMs: 12.1);
        Assert.True(congestedNetRtt - menuNetRtt > 15.0);
    }

    [Fact]
    public void Distributed_default_profiles_resolve_PicoSpacePro_SamsungGalaxyXR_and_SteamFrame()
    {
        var tempDir = CreateTempDir();
        try
        {
            var defaultPath = Path.Combine(tempDir, HeadsetProfileStore.DefaultFileName);
            var customPath = Path.Combine(tempDir, HeadsetProfileStore.CustomFileName);
            File.Copy(RepoDefaultProfilesPath(), defaultPath);
            var store = new HeadsetProfileStore(defaultPath, customPath);

            var pico = store.ResolveForHeadset(new ClientDeviceHint(
                ControllerFamily.Generic, false, "Pico", "PICO Space Pro", "swan", "PICO OpenXR", ""), out var picoKey);
            Assert.Equal("PicoSpacePro", picoKey);
            Assert.Equal(HeadsetProfileSource.DistributedDefault, pico.Source);
            Assert.InRange(pico.Settings.BitrateMbps, 1, 2000);
            Assert.InRange(pico.Settings.PeripheralMultiplier, 0.05, 1.0);
            Assert.InRange(pico.Settings.FocusMultiplier, 0.1, 2.0);
            Assert.Equal("hybrid", pico.Settings.VideoCodec);

            var galaxy = store.ResolveForHeadset(new ClientDeviceHint(
                ControllerFamily.Generic, false, "Samsung", "Galaxy XR", "moohan", "Android XR", ""), out var galaxyKey);
            Assert.Equal("SamsungGalaxyXR", galaxyKey);
            Assert.Equal(HeadsetProfileSource.DistributedDefault, galaxy.Source);
            Assert.InRange(galaxy.Settings.BitrateMbps, 1, 2000);
            Assert.InRange(galaxy.Settings.PeripheralMultiplier, 0.05, 1.0);
            Assert.InRange(galaxy.Settings.FocusMultiplier, 0.1, 2.0);
            Assert.Equal("hybrid", galaxy.Settings.VideoCodec);

            var frame = store.ResolveForHeadset(new ClientDeviceHint(
                ControllerFamily.Generic, false, "Valve", "Steam Frame", "deckard", "SteamVR OpenXR", ""), out var frameKey);
            Assert.Equal("SteamFrame", frameKey);
            Assert.Equal(HeadsetProfileSource.DistributedDefault, frame.Source);
            Assert.InRange(frame.Settings.BitrateMbps, 1, 2000);
            Assert.InRange(frame.Settings.PeripheralMultiplier, 0.05, 1.0);
            Assert.InRange(frame.Settings.FocusMultiplier, 0.1, 2.0);
            Assert.Equal("hybrid", frame.Settings.VideoCodec);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Load_CorruptPrimaryFile_RecoversFromBackup()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "pyrolink-atomic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string path = Path.Combine(tempDir, "profiles.json");
            AtomicFileHelper.WriteAllTextAtomic(path, "{\"version\":1}");
            AtomicFileHelper.WriteAllTextAtomic(path, "{\"version\":2}"); // creates .bak with version 1
            File.WriteAllText(path, "{corrupt json!!!");

            var recovered = AtomicFileHelper.ReadJsonWithBackupFallback(
                path,
                s => System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(s));
            Assert.NotNull(recovered);
            Assert.Equal(1, recovered["version"]);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void HapticsStrengthPercent_DefaultsTo100ForLegacyJson_AndRoundTripsCustomValue()
    {
        var tempDir = CreateTempDir();
        try
        {
            var defaultPath = Path.Combine(tempDir, HeadsetProfileStore.DefaultFileName);
            var customPath = Path.Combine(tempDir, HeadsetProfileStore.CustomFileName);
            File.Copy(RepoDefaultProfilesPath(), defaultPath);

            // Legacy JSON without HapticsStrengthPercent must default to 100.
            var store = new HeadsetProfileStore(defaultPath, customPath);
            var def = store.ResolveByKey("Quest3");
            Assert.Equal(100, def.Settings.HapticsStrengthPercent);
            Assert.Equal(100, def.Settings.ToStreamerOptions().HapticsStrengthPercent);

            // Save custom 65% and reload from disk.
            store.SaveCustomProfile("Quest3", def.Settings with { HapticsStrengthPercent = 65 });
            var reloaded = new HeadsetProfileStore(defaultPath, customPath);
            var custom = reloaded.ResolveByKey("Quest3");
            Assert.Equal(65, custom.Settings.HapticsStrengthPercent);
            Assert.Equal(65, custom.Settings.ToStreamerOptions().HapticsStrengthPercent);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void HandTrackingMode_DefaultsToOffForLegacyJson_AndRoundTripsModes()
    {
        var tempDir = CreateTempDir();
        try
        {
            var defaultPath = Path.Combine(tempDir, HeadsetProfileStore.DefaultFileName);
            var customPath = Path.Combine(tempDir, HeadsetProfileStore.CustomFileName);
            File.Copy(RepoDefaultProfilesPath(), defaultPath);

            var store = new HeadsetProfileStore(defaultPath, customPath);
            var def = store.ResolveByKey("Quest3");
            Assert.Equal(HandTrackingMode.Off, def.Settings.HandTrackingMode);
            Assert.Equal(HandTrackingMode.Off, def.Settings.ToStreamerOptions().HandTrackingMode);

            foreach (var mode in new[] { HandTrackingMode.ControllerFingers, HandTrackingMode.HandsAndControllers })
            {
                store.SaveCustomProfile("Quest3", def.Settings with { HandTrackingMode = mode });
                var reloaded = new HeadsetProfileStore(defaultPath, customPath);
                var custom = reloaded.ResolveByKey("Quest3");
                Assert.Equal(mode, custom.Settings.HandTrackingMode);
                Assert.Equal(mode, custom.Settings.ToStreamerOptions().HandTrackingMode);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void HeadsetProfileSettings_DefaultsToHeadsetAndPc_WhenFieldMissingFromLegacyJson()
    {
        var legacy = System.Text.Json.JsonSerializer.Deserialize<HeadsetProfileSettings>("""{"BitrateMbps": 500}""");
        Assert.NotNull(legacy);
        Assert.Equal(AudioOutputMode.HeadsetAndPc, legacy!.AudioOutputMode);
        Assert.Equal(AudioOutputMode.HeadsetAndPc, legacy.ToStreamerOptions().AudioOutputMode);
    }

    [Fact]
    public void HeadsetProfileSettings_PersistsAudioOutputMode_RoundTrip()
    {
        var tempDir = CreateTempDir();
        try
        {
            var defaultPath = Path.Combine(tempDir, HeadsetProfileStore.DefaultFileName);
            var customPath = Path.Combine(tempDir, HeadsetProfileStore.CustomFileName);
            File.Copy(RepoDefaultProfilesPath(), defaultPath);

            var store = new HeadsetProfileStore(defaultPath, customPath);
            var def = store.ResolveByKey("Quest3");
            foreach (var mode in new[] { AudioOutputMode.HeadsetOnly, AudioOutputMode.PcOnly, AudioOutputMode.HeadsetAndPc })
            {
                store.SaveCustomProfile("Quest3", def.Settings with { AudioOutputMode = mode });
                var reloaded = new HeadsetProfileStore(defaultPath, customPath);
                var custom = reloaded.ResolveByKey("Quest3");
                Assert.Equal(mode, custom.Settings.AudioOutputMode);
                Assert.Equal(mode, custom.Settings.ToStreamerOptions().AudioOutputMode);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void HeadsetProfileSettings_PersistsLighthouseCameraFingersMode()
    {
        var tempDir = CreateTempDir();
        try
        {
            var defaultPath = Path.Combine(tempDir, HeadsetProfileStore.DefaultFileName);
            var customPath = Path.Combine(tempDir, HeadsetProfileStore.CustomFileName);
            File.Copy(RepoDefaultProfilesPath(), defaultPath);

            var store = new HeadsetProfileStore(defaultPath, customPath);
            var def = store.ResolveByKey("Quest3");
            store.SaveCustomProfile("Quest3", def.Settings with { HandTrackingMode = HandTrackingMode.LighthouseCameraFingers });

            var reloaded = new HeadsetProfileStore(defaultPath, customPath);
            var custom = reloaded.ResolveByKey("Quest3");
            Assert.Equal(HandTrackingMode.LighthouseCameraFingers, custom.Settings.HandTrackingMode);
            Assert.Equal(3, (int)custom.Settings.HandTrackingMode);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void HeadsetProfileSettings_AutomaticOverrideToggles_DefaultOnAndPersist()
    {
        var tempDir = CreateTempDir();
        try
        {
            var defaultPath = Path.Combine(tempDir, HeadsetProfileStore.DefaultFileName);
            var customPath = Path.Combine(tempDir, HeadsetProfileStore.CustomFileName);
            File.Copy(RepoDefaultProfilesPath(), defaultPath);

            var store = new HeadsetProfileStore(defaultPath, customPath);
            var def = store.ResolveByKey("PlayForDreamMR");
            Assert.True(def.Settings.AdaptiveBitrate);
            Assert.True(def.Settings.HeadsetGpuGovernor);
            Assert.True(def.Settings.ConditionalReplenishment);

            var defOpts = def.Settings.ToStreamerOptions();
            Assert.True(defOpts.AdaptiveBitrate);
            Assert.True(defOpts.HeadsetGpuGovernor);
            Assert.True(defOpts.ConditionalReplenishment);

            var locked = def.Settings with
            {
                AdaptiveBitrate = false,
                HeadsetGpuGovernor = false,
                ConditionalReplenishment = false,
            };
            Assert.False(def.Settings.ValueEquals(locked));
            Assert.False(def.Settings.ValueEquals(def.Settings with { AdaptiveBitrate = false }));
            Assert.False(def.Settings.ValueEquals(def.Settings with { HeadsetGpuGovernor = false }));
            Assert.False(def.Settings.ValueEquals(def.Settings with { ConditionalReplenishment = false }));

            store.SaveCustomProfile("PlayForDreamMR", locked);
            var reloaded = new HeadsetProfileStore(defaultPath, customPath).ResolveByKey("PlayForDreamMR");
            Assert.False(reloaded.Settings.AdaptiveBitrate);
            Assert.False(reloaded.Settings.HeadsetGpuGovernor);
            Assert.False(reloaded.Settings.ConditionalReplenishment);

            var opts = reloaded.Settings.ToStreamerOptions();
            Assert.False(opts.AdaptiveBitrate);
            Assert.False(opts.HeadsetGpuGovernor);
            Assert.False(opts.ConditionalReplenishment);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void VideoCodecAndHardwareWarpMode_PersistPerHeadsetProfile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pyrolinkvr-profile-codec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var defaultPath = Path.Combine(tempDir, HeadsetProfileStore.DefaultFileName);
            var customPath = Path.Combine(tempDir, HeadsetProfileStore.CustomFileName);
            File.Copy(RepoDefaultProfilesPath(), defaultPath);

            var store = new HeadsetProfileStore(defaultPath, customPath);
            var q3 = store.ResolveByKey("Quest3").Settings;
            var updated = q3 with { VideoCodec = "hevc", HardwareWarpMode = "gentle" };
            Assert.False(q3.ValueEquals(updated));

            store.SaveCustomProfile("Quest3", updated);
            var reloaded = new HeadsetProfileStore(defaultPath, customPath).ResolveByKey("Quest3");
            Assert.Equal("hevc", reloaded.Settings.VideoCodec);
            Assert.Equal("gentle", reloaded.Settings.HardwareWarpMode);
            var opts = reloaded.Settings.ToStreamerOptions();
            Assert.Equal(PyrolinkVR.Video.VideoCodecId.Hevc, opts.VideoCodec);
            Assert.Equal(HardwareFoveationWarpMode.Gentle, opts.HardwareWarpMode);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void HybridIsGlobalAndHeadsetProfileDefault_IncludingSteamFrame()
    {
        Assert.Equal("hybrid", GlobalStreamerSettings.Default.VideoCodec);
        var tempDir = CreateTempDir();
        try
        {
            var defaultPath = Path.Combine(tempDir, HeadsetProfileStore.DefaultFileName);
            var customPath = Path.Combine(tempDir, HeadsetProfileStore.CustomFileName);
            File.Copy(RepoDefaultProfilesPath(), defaultPath);
            var store = new HeadsetProfileStore(defaultPath, customPath);

            var pfdm = store.ResolveByKey("PlayForDreamMR").Settings;
            Assert.Equal("hybrid", pfdm.VideoCodec);
            Assert.InRange(pfdm.BitrateMbps, 1, 2000);

            var q3 = store.ResolveByKey("Quest3").Settings;
            Assert.Equal("hybrid", q3.VideoCodec);
            Assert.InRange(q3.BitrateMbps, 1, 2000);
            Assert.InRange(q3.PeripheralMultiplier, 0.05, 1.0);

            var q2 = store.ResolveByKey("Quest2").Settings;
            Assert.Equal("hybrid", q2.VideoCodec);
            Assert.InRange(q2.BitrateMbps, 1, 2000);

            var frame = store.ResolveByKey("SteamFrame").Settings;
            Assert.Equal("hybrid", frame.VideoCodec);
            Assert.InRange(frame.BitrateMbps, 1, 2000);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
