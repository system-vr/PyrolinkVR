using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using PyrolinkVR.Encode;
using Xunit;

namespace PyrolinkVR.BringUp.Tests;

public class ReleaseUpdateCheckerTests
{
    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "PyrolinkVR_UpdateTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        public string? LastIfNoneMatch { get; private set; }
        public string? LastUserAgent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            LastIfNoneMatch = request.Headers.TryGetValues("If-None-Match", out var vals)
                ? string.Join(",", vals)
                : null;
            LastUserAgent = request.Headers.UserAgent.ToString();
            return Task.FromResult(responder(request));
        }
    }

    [Theory]
    [InlineData("v0.120", 0, 120, 0)]
    [InlineData("V0.120", 0, 120, 0)]
    [InlineData("0.120", 0, 120, 0)]
    [InlineData("v1.2.3", 1, 2, 3)]
    public void TryParseReleaseTag_ParsesStableTags(string tag, int major, int minor, int build)
    {
        Assert.True(ReleaseUpdateChecker.TryParseReleaseTag(tag, out var ver));
        Assert.Equal(new Version(major, minor, build, 0), ver);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("v0.120-rc1")]
    [InlineData("v0.120-beta.1")]
    [InlineData("v0.120+meta")]
    [InlineData("release-latest")]
    public void TryParseReleaseTag_RejectsInvalidAndPrereleaseTags(string? tag)
    {
        Assert.False(ReleaseUpdateChecker.TryParseReleaseTag(tag, out _));
    }

    [Fact]
    public void IsNewerVersion_NormalizesMissingComponents()
    {
        var current = new Version(0, 119, 0, 0);
        Assert.True(ReleaseUpdateChecker.IsNewerVersion(current, new Version(0, 120)));
        Assert.True(ReleaseUpdateChecker.IsNewerVersion(current, new Version(1, 0)));
        Assert.True(ReleaseUpdateChecker.IsNewerVersion(current, new Version(0, 119, 1)));
        Assert.False(ReleaseUpdateChecker.IsNewerVersion(current, new Version(0, 119)));
        Assert.False(ReleaseUpdateChecker.IsNewerVersion(current, new Version(0, 118)));
    }

    [Theory]
    [InlineData("https://github.com/system-vr/PyrolinkVR/releases", true)]
    [InlineData("https://github.com/system-vr/PyrolinkVR/releases/tag/v0.120", true)]
    [InlineData("http://github.com/system-vr/PyrolinkVR/releases/tag/v0.120", false)]
    [InlineData("https://evil.example/system-vr/PyrolinkVR/releases/tag/v0.120", false)]
    [InlineData("https://github.com/other/repo/releases/tag/v0.120", false)]
    [InlineData("https://user@github.com/system-vr/PyrolinkVR/releases/tag/v0.120", false)]
    [InlineData("not-a-url", false)]
    public void IsAllowedReleaseUrl_ValidatesOfficialHttpsPathOnly(string url, bool expected)
    {
        Assert.Equal(expected, ReleaseUpdateChecker.IsAllowedReleaseUrl(url));
    }

    [Fact]
    public void IsCheckDue_RespectsOptInAndSevenDayInterval()
    {
        var now = new DateTimeOffset(2026, 12, 24, 18, 0, 0, TimeSpan.Zero);

        var disabled = GlobalStreamerSettings.Default;
        Assert.False(disabled.CheckForUpdates);
        Assert.False(ReleaseUpdateChecker.IsCheckDue(disabled, now));

        var enabledNeverChecked = disabled with { CheckForUpdates = true, LastUpdateCheckUtc = null };
        Assert.True(ReleaseUpdateChecker.IsCheckDue(enabledNeverChecked, now));

        var checkedSixDaysAgo = enabledNeverChecked with { LastUpdateCheckUtc = now - TimeSpan.FromDays(6) };
        Assert.False(ReleaseUpdateChecker.IsCheckDue(checkedSixDaysAgo, now));

        var checkedSevenDaysAgo = enabledNeverChecked with { LastUpdateCheckUtc = now - TimeSpan.FromDays(7) };
        Assert.True(ReleaseUpdateChecker.IsCheckDue(checkedSevenDaysAgo, now));
    }

    [Fact]
    public void ParseLatestReleaseResponse_HandlesUpdateUpToDatePrereleaseAndUntrustedUrl()
    {
        var current = new Version(0, 119, 0, 0);

        var newerJson = """
            {
              "tag_name": "v0.120",
              "name": "PyrolinkVR 0.120",
              "html_url": "https://github.com/system-vr/PyrolinkVR/releases/tag/v0.120",
              "draft": false,
              "prerelease": false
            }
            """;
        var res = ReleaseUpdateChecker.ParseLatestReleaseResponse(newerJson, current, "\"etag-1\"");
        Assert.Equal(ReleaseCheckStatus.UpdateAvailable, res.Status);
        Assert.NotNull(res.Latest);
        Assert.Equal("v0.120", res.Latest!.TagName);
        Assert.Equal("https://github.com/system-vr/PyrolinkVR/releases/tag/v0.120", res.Latest.ReleaseUrl);

        var sameJson = """{"tag_name":"v0.119","html_url":"https://github.com/system-vr/PyrolinkVR/releases/tag/v0.119","draft":false,"prerelease":false}""";
        Assert.Equal(ReleaseCheckStatus.UpToDate, ReleaseUpdateChecker.ParseLatestReleaseResponse(sameJson, current).Status);

        var preJson = """{"tag_name":"v0.120","html_url":"https://github.com/system-vr/PyrolinkVR/releases/tag/v0.120","draft":false,"prerelease":true}""";
        Assert.Equal(ReleaseCheckStatus.UpToDate, ReleaseUpdateChecker.ParseLatestReleaseResponse(preJson, current).Status);

        var untrustedUrlJson = """{"tag_name":"v0.120","html_url":"https://evil.example/download.exe","draft":false,"prerelease":false}""";
        var sanitized = ReleaseUpdateChecker.ParseLatestReleaseResponse(untrustedUrlJson, current);
        Assert.Equal(ReleaseCheckStatus.UpdateAvailable, sanitized.Status);
        Assert.Equal(ReleaseUpdateChecker.ReleasesPageUrl, sanitized.Latest!.ReleaseUrl);
    }

    [Fact]
    public async Task ReleaseUpdateMonitor_SkipsWhenOptOut_ChecksWeeklyWhenOptIn_AndPersistsDismissal()
    {
        var tempDir = CreateTempDir();
        try
        {
            var store = new GlobalStreamerSettingsStore(Path.Combine(tempDir, GlobalStreamerSettingsStore.FileName));
            var now = new DateTimeOffset(2026, 12, 24, 18, 0, 0, TimeSpan.Zero);
            var handler = new StubHttpHandler(_ =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"tag_name":"v0.120","name":"PyrolinkVR 0.120","html_url":"https://github.com/system-vr/PyrolinkVR/releases/tag/v0.120","draft":false,"prerelease":false}""",
                        Encoding.UTF8,
                        "application/json"),
                };
                resp.Headers.ETag = new EntityTagHeaderValue("\"abc123\"");
                return resp;
            });

            using var monitor = new ReleaseUpdateMonitor(
                store,
                new Version(0, 119, 0, 0),
                startBackgroundTimer: false,
                utcNow: () => now,
                handler: handler);

            // Opted out by default: zero HTTP calls.
            var skipped = await monitor.CheckIfDueAsync();
            Assert.Equal(ReleaseCheckStatus.Skipped, skipped.Status);
            Assert.Equal(0, handler.CallCount);
            Assert.Null(monitor.AvailableRelease);

            // Opt in and run check -> finds v0.120 and persists timestamp + ETag.
            store.Update(s => s with { CheckForUpdates = true });
            var found = await monitor.CheckIfDueAsync();
            Assert.Equal(ReleaseCheckStatus.UpdateAvailable, found.Status);
            Assert.Equal(1, handler.CallCount);
            Assert.NotNull(monitor.AvailableRelease);
            Assert.Equal("v0.120", monitor.AvailableRelease!.TagName);

            var saved = store.Load();
            Assert.Equal(now, saved.LastUpdateCheckUtc);
            Assert.Equal("\"abc123\"", saved.LastReleaseETag);
            Assert.Equal("v0.120", saved.LastKnownReleaseTag);

            // Within 7 days, another automatic check is skipped.
            now += TimeSpan.FromDays(3);
            var skippedMidWeek = await monitor.CheckIfDueAsync();
            Assert.Equal(ReleaseCheckStatus.Skipped, skippedMidWeek.Status);
            Assert.Equal(1, handler.CallCount);

            // Dismiss persists tag and hides notification even on restart.
            monitor.DismissAvailableRelease();
            Assert.Null(monitor.AvailableRelease);
            Assert.Equal("v0.120", store.Load().DismissedUpdateTag);

            using var monitorAfterRestart = new ReleaseUpdateMonitor(
                store,
                new Version(0, 119, 0, 0),
                startBackgroundTimer: false,
                utcNow: () => now,
                handler: handler);
            Assert.Null(monitorAfterRestart.AvailableRelease);

            // Manual CheckNow clears dismissal for that tag and forces a fresh check without ETag.
            var manual = await monitorAfterRestart.CheckNowAsync();
            Assert.Equal(ReleaseCheckStatus.UpdateAvailable, manual.Status);
            Assert.Equal(2, handler.CallCount);
            Assert.Null(handler.LastIfNoneMatch);
            Assert.Equal("v0.120", monitorAfterRestart.AvailableRelease!.TagName);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ReleaseUpdateMonitor_Handles304NotModifiedWithoutClearingCachedUpdate()
    {
        var tempDir = CreateTempDir();
        try
        {
            var store = new GlobalStreamerSettingsStore(Path.Combine(tempDir, GlobalStreamerSettingsStore.FileName));
            var now = new DateTimeOffset(2026, 12, 24, 18, 0, 0, TimeSpan.Zero);
            store.Save(GlobalStreamerSettings.Default with
            {
                CheckForUpdates = true,
                LastUpdateCheckUtc = now - TimeSpan.FromDays(8),
                LastReleaseETag = "\"etag-304\"",
                LastKnownReleaseTag = "v0.120",
                LastKnownReleaseUrl = "https://github.com/system-vr/PyrolinkVR/releases/tag/v0.120",
            });

            var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotModified));
            using var monitor = new ReleaseUpdateMonitor(
                store,
                new Version(0, 119, 0, 0),
                startBackgroundTimer: false,
                utcNow: () => now,
                handler: handler);

            var res = await monitor.CheckIfDueAsync();
            Assert.Equal(ReleaseCheckStatus.NotModified, res.Status);
            Assert.Equal("\"etag-304\"", handler.LastIfNoneMatch);
            Assert.Equal(now, store.Load().LastUpdateCheckUtc);
            Assert.NotNull(monitor.AvailableRelease);
            Assert.Equal("v0.120", monitor.AvailableRelease!.TagName);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class BlockingHttpHandler : HttpMessageHandler
    {
        public TaskCompletionSource RequestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task ReleaseUpdateMonitor_DisposeDuringInFlightRequestDoesNotThrow()
    {
        var tempDir = CreateTempDir();
        try
        {
            var store = new GlobalStreamerSettingsStore(Path.Combine(tempDir, GlobalStreamerSettingsStore.FileName));
            store.Save(GlobalStreamerSettings.Default with { CheckForUpdates = true });

            using var handler = new BlockingHttpHandler();
            var monitor = new ReleaseUpdateMonitor(
                store,
                new Version(0, 119, 0, 0),
                startBackgroundTimer: false,
                handler: handler);

            var checkTask = monitor.CheckNowAsync();
            await handler.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            monitor.Dispose();
            var result = await checkTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(ReleaseCheckStatus.Skipped, result.Status);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ParseLatestReleaseResponse_ExtractsTrustedAssetDownloadUrls_AndRejectsUntrustedHosts()
    {
        var json = """
            {
              "tag_name": "v0.122",
              "name": "PyrolinkVR 0.122",
              "html_url": "https://github.com/system-vr/PyrolinkVR/releases/tag/v0.122",
              "body": "- Fixed dual-GPU zero-copy\n- Added USB sideloader",
              "draft": false,
              "prerelease": false,
              "assets": [
                {
                  "name": "PyrolinkVR-0.122-setup.exe",
                  "browser_download_url": "https://github.com/system-vr/PyrolinkVR/releases/download/v0.122/PyrolinkVR-0.122-setup.exe"
                },
                {
                  "name": "pyrolinkvr-0.122-android.apk",
                  "browser_download_url": "https://github.com/system-vr/PyrolinkVR/releases/download/v0.122/pyrolinkvr-0.122-android.apk"
                },
                {
                  "name": "SHA256SUMS.txt",
                  "browser_download_url": "https://github.com/system-vr/PyrolinkVR/releases/download/v0.122/SHA256SUMS.txt"
                }
              ]
            }
            """;

        var res = ReleaseUpdateChecker.ParseLatestReleaseResponse(json, new Version(0, 121));
        Assert.Equal(ReleaseCheckStatus.UpdateAvailable, res.Status);
        Assert.NotNull(res.Latest);
        Assert.True(res.Latest!.CanSelfUpdateWindows);
        Assert.True(res.Latest.HasVerifiedAndroidApk);
        Assert.Equal("PyrolinkVR-0.122-setup.exe", res.Latest.WindowsSetupName);
        Assert.Equal("pyrolinkvr-0.122-android.apk", res.Latest.AndroidApkName);
        Assert.Contains("USB sideloader", res.Latest.ReleaseNotes);

        Assert.False(ReleaseUpdateChecker.IsAllowedAssetDownloadUrl("https://evil.example/system-vr/PyrolinkVR/releases/download/v0.122/a.exe"));
        Assert.False(ReleaseUpdateChecker.IsAllowedAssetDownloadUrl("http://github.com/system-vr/PyrolinkVR/releases/download/v0.122/a.exe"));
    }

    [Fact]
    public void TryParseSha256Sums_HandlesStandardAndBinaryPrefixLines()
    {
        var hash1 = new string('a', 64);
        var hash2 = new string('B', 64);
        var manifest = $"{hash1}  PyrolinkVR-0.122-setup.exe\r\n{hash2} *pyrolinkvr-0.122-android.apk\n";

        Assert.True(ReleaseUpdateChecker.TryParseSha256Sums(manifest, "PyrolinkVR-0.122-setup.exe", out var parsed1));
        Assert.Equal(hash1, parsed1);

        Assert.True(ReleaseUpdateChecker.TryParseSha256Sums(manifest, "pyrolinkvr-0.122-android.apk", out var parsed2));
        Assert.Equal(hash2.ToLowerInvariant(), parsed2);

        Assert.False(ReleaseUpdateChecker.TryParseSha256Sums(manifest, "missing.exe", out _));
    }

    [Fact]
    public async Task ReleaseAssetDownloader_VerifiesSha256_AndDeletesTamperedPayload()
    {
        var tempDir = CreateTempDir();
        try
        {
            var payload = Encoding.UTF8.GetBytes("pyrolinkvr-verified-payload-bytes");
            var goodHash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            var assetUrl = "https://github.com/system-vr/PyrolinkVR/releases/download/v0.122/PyrolinkVR-0.122-setup.exe";
            var sumsUrl = "https://github.com/system-vr/PyrolinkVR/releases/download/v0.122/SHA256SUMS.txt";

            var goodHandler = new StubHttpHandler(req =>
            {
                if (req.RequestUri?.AbsoluteUri == sumsUrl)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{goodHash}  PyrolinkVR-0.122-setup.exe\n") };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            });

            var dest = Path.Combine(tempDir, "PyrolinkVR-0.122-setup.exe");
            var resultPath = await ReleaseAssetDownloader.DownloadAndVerifyAssetAsync(
                assetUrl, "PyrolinkVR-0.122-setup.exe", sumsUrl, dest, handler: goodHandler);
            Assert.Equal(dest, resultPath);
            Assert.Equal(payload, await File.ReadAllBytesAsync(dest));

            var badHandler = new StubHttpHandler(req =>
            {
                if (req.RequestUri?.AbsoluteUri == sumsUrl)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{goodHash}  PyrolinkVR-0.122-setup.exe\n") };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("tampered")) };
            });

            var badDest = Path.Combine(tempDir, "tampered-setup.exe");
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ReleaseAssetDownloader.DownloadAndVerifyAssetAsync(
                    assetUrl, "PyrolinkVR-0.122-setup.exe", sumsUrl, badDest, handler: badHandler));
            Assert.False(File.Exists(badDest));
            Assert.False(File.Exists(badDest + ".part"));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
