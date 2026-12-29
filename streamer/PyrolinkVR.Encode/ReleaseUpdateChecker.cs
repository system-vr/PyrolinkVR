using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace PyrolinkVR.Encode;

public enum ReleaseCheckStatus
{
    UpToDate = 0,
    UpdateAvailable = 1,
    NotModified = 2,
    Skipped = 3,
    Failed = 4,
}

public sealed record ReleaseInfo(
    string TagName,
    Version ParsedVersion,
    string ReleaseUrl,
    string? Title = null,
    string? WindowsSetupUrl = null,
    string? WindowsSetupName = null,
    string? AndroidApkUrl = null,
    string? AndroidApkName = null,
    string? ChecksumsUrl = null,
    string? ReleaseNotes = null)
{
    public bool CanSelfUpdateWindows =>
        !string.IsNullOrWhiteSpace(WindowsSetupUrl) &&
        !string.IsNullOrWhiteSpace(WindowsSetupName) &&
        !string.IsNullOrWhiteSpace(ChecksumsUrl);

    public bool HasVerifiedAndroidApk =>
        !string.IsNullOrWhiteSpace(AndroidApkUrl) &&
        !string.IsNullOrWhiteSpace(AndroidApkName) &&
        !string.IsNullOrWhiteSpace(ChecksumsUrl);
}

public sealed record ReleaseCheckResult(
    ReleaseCheckStatus Status,
    ReleaseInfo? Latest,
    string? ETag,
    string? ErrorMessage = null);

/// <summary>
/// Read-only, strictly opt-in GitHub Releases checker for PyrolinkVR.
/// Never downloads or executes binaries; only surfaces a link to the validated GitHub Releases page.
/// </summary>
public static class ReleaseUpdateChecker
{
    public const string ReleasesPageUrl = "https://github.com/system-vr/PyrolinkVR/releases";
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/system-vr/PyrolinkVR/releases/latest";
    public const string ReleaseByTagApiUrlPrefix = "https://api.github.com/repos/system-vr/PyrolinkVR/releases/tags/";
    public static readonly TimeSpan DefaultCheckInterval = TimeSpan.FromDays(7);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Parses a stable GitHub release tag (for example <c>v0.120</c> or <c>0.120.1</c>) into a
    /// normalized 4-part <see cref="Version"/>. Prerelease tags containing <c>-</c> are rejected.
    /// </summary>
    public static bool TryParseReleaseTag(string? tag, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag))
            return false;

        var trimmed = tag.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
            trimmed = trimmed[1..];

        // Exclude prereleases (e.g. v0.120-rc1) and build-metadata suffixes.
        if (trimmed.Contains('-') || trimmed.Contains('+'))
            return false;

        if (!Version.TryParse(trimmed, out var parsed))
            return false;

        version = NormalizeVersion(parsed);
        return true;
    }

    public static Version NormalizeVersion(Version v)
    {
        ArgumentNullException.ThrowIfNull(v);
        return new Version(
            Math.Max(0, v.Major),
            Math.Max(0, v.Minor),
            Math.Max(0, v.Build),
            Math.Max(0, v.Revision));
    }

    public static bool IsNewerVersion(Version current, Version candidate) =>
        NormalizeVersion(candidate) > NormalizeVersion(current);

    /// <summary>
    /// Validates that a release URL points strictly to the official GitHub Releases page over HTTPS.
    /// </summary>
    public static bool IsAllowedReleaseUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrEmpty(uri.UserInfo))
            return false;

        var path = uri.AbsolutePath;
        return path.Equals("/system-vr/PyrolinkVR/releases", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith("/system-vr/PyrolinkVR/releases/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Validates that a downloadable release asset URL points strictly to an official
    /// GitHub Releases download path over HTTPS.
    /// </summary>
    public static bool IsAllowedAssetDownloadUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrEmpty(uri.UserInfo))
            return false;

        return uri.AbsolutePath.StartsWith("/system-vr/PyrolinkVR/releases/download/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parses a <c>SHA256SUMS.txt</c> manifest produced by <c>sha256sum</c> and extracts the
    /// expected 64-character hex digest for <paramref name="fileName"/>.
    /// </summary>
    public static bool TryParseSha256Sums(string? content, string fileName, out string sha256Hex)
    {
        sha256Hex = string.Empty;
        if (string.IsNullOrWhiteSpace(content) || string.IsNullOrWhiteSpace(fileName))
            return false;

        var target = Path.GetFileName(fileName.Trim());
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length < 66)
                continue;

            var hash = line[..64];
            bool validHex = true;
            for (var i = 0; i < 64; i++)
            {
                var c = hash[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                {
                    validHex = false;
                    break;
                }
            }
            if (!validHex)
                continue;

            var rest = line[64..].TrimStart();
            if (rest.StartsWith('*'))
                rest = rest[1..].TrimStart();
            var entryName = Path.GetFileName(rest.Trim());
            if (string.Equals(entryName, target, StringComparison.OrdinalIgnoreCase))
            {
                sha256Hex = hash.ToLowerInvariant();
                return true;
            }
        }
        return false;
    }

    public static bool IsCheckDue(GlobalStreamerSettings settings, DateTimeOffset nowUtc, TimeSpan? interval = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.CheckForUpdates)
            return false;
        if (settings.LastUpdateCheckUtc is null)
            return true;

        var effectiveInterval = interval ?? DefaultCheckInterval;
        return (nowUtc - settings.LastUpdateCheckUtc.Value) >= effectiveInterval;
    }

    public static bool ShouldNotify(ReleaseInfo? release, string? dismissedTag) =>
        release is not null &&
        !string.Equals(release.TagName, dismissedTag, StringComparison.OrdinalIgnoreCase);

    public static ReleaseInfo? TryRestoreCachedAvailableRelease(GlobalStreamerSettings settings, Version currentVersion)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.CheckForUpdates)
            return null;
        if (!TryParseReleaseTag(settings.LastKnownReleaseTag, out var cachedVersion))
            return null;
        if (!IsNewerVersion(currentVersion, cachedVersion))
            return null;

        var tag = settings.LastKnownReleaseTag!.Trim();
        var url = IsAllowedReleaseUrl(settings.LastKnownReleaseUrl)
            ? settings.LastKnownReleaseUrl!.Trim()
            : ReleasesPageUrl;
        var info = new ReleaseInfo(tag, cachedVersion, url);
        return ShouldNotify(info, settings.DismissedUpdateTag) ? info : null;
    }

    public static ReleaseCheckResult ParseLatestReleaseResponse(
        string json,
        Version currentVersion,
        string? etag = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new ReleaseCheckResult(ReleaseCheckStatus.Failed, null, etag, "Unexpected GitHub API payload.");

            if (root.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True)
                return new ReleaseCheckResult(ReleaseCheckStatus.UpToDate, null, etag);
            if (root.TryGetProperty("prerelease", out var preProp) && preProp.ValueKind == JsonValueKind.True)
                return new ReleaseCheckResult(ReleaseCheckStatus.UpToDate, null, etag);

            var tagName = root.TryGetProperty("tag_name", out var tagProp) && tagProp.ValueKind == JsonValueKind.String
                ? tagProp.GetString()?.Trim()
                : null;
            if (string.IsNullOrEmpty(tagName) || !TryParseReleaseTag(tagName, out var latestVersion))
                return new ReleaseCheckResult(ReleaseCheckStatus.Failed, null, etag, "Unrecognized release tag.");

            var rawUrl = root.TryGetProperty("html_url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String
                ? urlProp.GetString()?.Trim()
                : null;
            var safeUrl = IsAllowedReleaseUrl(rawUrl) ? rawUrl! : ReleasesPageUrl;

            var title = root.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                ? nameProp.GetString()?.Trim()
                : null;

            string? winSetupUrl = null;
            string? winSetupName = null;
            string? androidApkUrl = null;
            string? androidApkName = null;
            string? checksumsUrl = null;

            if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsProp.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object)
                        continue;
                    var aName = asset.TryGetProperty("name", out var anp) && anp.ValueKind == JsonValueKind.String
                        ? anp.GetString()?.Trim()
                        : null;
                    var aUrl = asset.TryGetProperty("browser_download_url", out var aup) && aup.ValueKind == JsonValueKind.String
                        ? aup.GetString()?.Trim()
                        : null;
                    if (string.IsNullOrEmpty(aName) || !IsAllowedAssetDownloadUrl(aUrl))
                        continue;

                    if (aName.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                    {
                        checksumsUrl = aUrl;
                    }
                    else if (aName.StartsWith("PyrolinkVR-", StringComparison.OrdinalIgnoreCase) &&
                             aName.EndsWith("-setup.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        winSetupName = aName;
                        winSetupUrl = aUrl;
                    }
                    else if (aName.StartsWith("pyrolinkvr-", StringComparison.OrdinalIgnoreCase) &&
                             aName.EndsWith("-android.apk", StringComparison.OrdinalIgnoreCase))
                    {
                        androidApkName = aName;
                        androidApkUrl = aUrl;
                    }
                }
            }

            string? notes = null;
            if (root.TryGetProperty("body", out var bodyProp) && bodyProp.ValueKind == JsonValueKind.String)
            {
                var rawBody = bodyProp.GetString()?.Trim();
                if (!string.IsNullOrEmpty(rawBody))
                    notes = rawBody.Length > 800 ? rawBody[..800].TrimEnd() + "..." : rawBody;
            }

            var info = new ReleaseInfo(
                tagName,
                latestVersion,
                safeUrl,
                title,
                WindowsSetupUrl: winSetupUrl,
                WindowsSetupName: winSetupName,
                AndroidApkUrl: androidApkUrl,
                AndroidApkName: androidApkName,
                ChecksumsUrl: checksumsUrl,
                ReleaseNotes: notes);
            var status = IsNewerVersion(currentVersion, latestVersion)
                ? ReleaseCheckStatus.UpdateAvailable
                : ReleaseCheckStatus.UpToDate;
            return new ReleaseCheckResult(status, info, etag);
        }
        catch (JsonException ex)
        {
            return new ReleaseCheckResult(ReleaseCheckStatus.Failed, null, etag, $"Invalid release JSON: {ex.Message}");
        }
    }

    public static Task<ReleaseCheckResult> CheckLatestAsync(
        Version currentVersion,
        string? etag = null,
        HttpMessageHandler? handler = null,
        CancellationToken ct = default) =>
        FetchReleaseApiAsync(LatestReleaseApiUrl, currentVersion, etag, handler, ct);

    /// <summary>
    /// Fetches metadata and verified asset download URLs for a specific release tag (e.g. <c>v0.121</c>).
    /// </summary>
    public static Task<ReleaseCheckResult> FetchReleaseByTagAsync(
        string tagName,
        Version currentVersion,
        HttpMessageHandler? handler = null,
        CancellationToken ct = default)
    {
        if (!TryParseReleaseTag(tagName, out _))
        {
            return Task.FromResult(new ReleaseCheckResult(
                ReleaseCheckStatus.Failed, null, null, $"Invalid release tag '{tagName}'."));
        }
        var trimmed = tagName.Trim();
        var apiUrl = ReleaseByTagApiUrlPrefix + Uri.EscapeDataString(trimmed);
        return FetchReleaseApiAsync(apiUrl, currentVersion, etag: null, handler, ct);
    }

    private static async Task<ReleaseCheckResult> FetchReleaseApiAsync(
        string apiUrl,
        Version currentVersion,
        string? etag,
        HttpMessageHandler? handler,
        CancellationToken ct)
    {
        var normCurrent = NormalizeVersion(currentVersion);
        using var client = handler is not null
            ? new HttpClient(handler, disposeHandler: false)
            : new HttpClient();
        client.Timeout = RequestTimeout;

        using var request = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.TryAddWithoutValidation("User-Agent", $"PyrolinkVR/{normCurrent.Major}.{normCurrent.Minor}");
        if (!string.IsNullOrWhiteSpace(etag))
            request.Headers.TryAddWithoutValidation("If-None-Match", etag);

        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            var respEtag = response.Headers.ETag?.ToString() ?? etag;
            if (response.StatusCode == HttpStatusCode.NotModified)
                return new ReleaseCheckResult(ReleaseCheckStatus.NotModified, null, respEtag);

            if (!response.IsSuccessStatusCode)
            {
                return new ReleaseCheckResult(
                    ReleaseCheckStatus.Failed,
                    null,
                    etag,
                    $"GitHub returned HTTP {(int)response.StatusCode}.");
            }

            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseLatestReleaseResponse(body, normCurrent, respEtag);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new ReleaseCheckResult(ReleaseCheckStatus.Skipped, null, etag, "Cancelled.");
        }
        catch (Exception ex)
        {
            return new ReleaseCheckResult(ReleaseCheckStatus.Failed, null, etag, ex.Message);
        }
    }
}

/// <summary>
/// Downloads official PyrolinkVR release assets (Windows setup installer or Android headset APK)
/// over HTTPS and verifies their SHA-256 digest against the release's <c>SHA256SUMS.txt</c>
/// before writing the final file.
/// </summary>
public static class ReleaseAssetDownloader
{
    public static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(5);

    public static async Task<string> DownloadAndVerifyAssetAsync(
        string assetUrl,
        string assetFileName,
        string? checksumsUrl,
        string destinationPath,
        IProgress<double>? progress = null,
        HttpMessageHandler? handler = null,
        CancellationToken ct = default)
    {
        if (!ReleaseUpdateChecker.IsAllowedAssetDownloadUrl(assetUrl))
            throw new InvalidOperationException("Refusing to download release asset from an untrusted URL.");
        if (!ReleaseUpdateChecker.IsAllowedAssetDownloadUrl(checksumsUrl))
            throw new InvalidOperationException("Release does not publish a trusted SHA256SUMS.txt manifest.");
        if (string.IsNullOrWhiteSpace(assetFileName))
            throw new ArgumentException("Asset filename is required.", nameof(assetFileName));
        if (string.IsNullOrWhiteSpace(destinationPath))
            throw new ArgumentException("Destination path is required.", nameof(destinationPath));

        using var client = handler is not null
            ? new HttpClient(handler, disposeHandler: false)
            : new HttpClient();
        client.Timeout = DownloadTimeout;
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "PyrolinkVR-Updater");

        // 1. Fetch and parse SHA256SUMS.txt first (fail closed if asset hash is absent).
        string sumsText;
        using (var sumsResp = await client.GetAsync(checksumsUrl, ct).ConfigureAwait(false))
        {
            if (!sumsResp.IsSuccessStatusCode)
                throw new InvalidOperationException($"Failed to download SHA256SUMS.txt (HTTP {(int)sumsResp.StatusCode}).");
            sumsText = await sumsResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }

        if (!ReleaseUpdateChecker.TryParseSha256Sums(sumsText, assetFileName, out var expectedHash))
            throw new InvalidOperationException($"SHA256SUMS.txt does not contain a checksum entry for '{assetFileName}'.");

        // 2. Reuse already-cached verified file if its hash already matches.
        var destDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(destDir))
            Directory.CreateDirectory(destDir);

        if (File.Exists(destinationPath))
        {
            var existingHash = await ComputeFileSha256HexAsync(destinationPath, ct).ConfigureAwait(false);
            if (string.Equals(existingHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                progress?.Report(1.0);
                return destinationPath;
            }
        }

        // 3. Stream download into a .part file while computing SHA-256 incrementally.
        var partPath = destinationPath + ".part";
        try
        {
            using var resp = await client.GetAsync(assetUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"Failed to download '{assetFileName}' (HTTP {(int)resp.StatusCode}).");

            var totalBytes = resp.Content.Headers.ContentLength ?? -1L;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fileStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long readTotal = 0;
                int read;
                while ((read = await netStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    hasher.AppendData(buffer, 0, read);
                    readTotal += read;
                    if (totalBytes > 0)
                        progress?.Report(Math.Clamp((double)readTotal / totalBytes, 0.0, 0.99));
                }
            }

            var actualHash = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"SHA-256 verification failed for '{assetFileName}' (expected {expectedHash[..12]}..., got {actualHash[..12]}...).");
            }

            File.Move(partPath, destinationPath, overwrite: true);
            progress?.Report(1.0);
            return destinationPath;
        }
        catch
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Launches a verified Inno Setup installer in silent upgrade mode with <c>/RELAUNCH=1</c>
    /// so PyrolinkVR restarts automatically once installation completes.
    /// </summary>
    public static void LaunchWindowsInstallerUpdate(string verifiedSetupExePath, Action<string>? log = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("In-app setup execution is Windows-only.");
        if (!File.Exists(verifiedSetupExePath))
            throw new FileNotFoundException("Verified setup installer not found.", verifiedSetupExePath);

        log?.Invoke($"  update      launching verified installer: {Path.GetFileName(verifiedSetupExePath)}");
        Process.Start(new ProcessStartInfo
        {
            FileName = verifiedSetupExePath,
            Arguments = "/SILENT /SP- /NORESTART /RELAUNCH=1",
            UseShellExecute = true,
        });
    }

    private static async Task<string> ComputeFileSha256HexAsync(string path, CancellationToken ct)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var buffer = new byte[81920];
        int read;
        while ((read = await fs.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
            hasher.AppendData(buffer, 0, read);
        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }
}

/// <summary>
/// Coordinates opt-in weekly background release checks and shares the latest available release
/// notification state across the tray icon and main window.
/// </summary>
public sealed class ReleaseUpdateMonitor : IDisposable
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollCadence = TimeSpan.FromHours(12);

    private readonly GlobalStreamerSettingsStore _store;
    private readonly Version _currentVersion;
    private readonly Action<string>? _log;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly HttpMessageHandler? _handler;
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Timer? _timer;
    private readonly object _stateLock = new();
    private ReleaseInfo? _availableRelease;
    private bool _disposed;

    public ReleaseUpdateMonitor(
        GlobalStreamerSettingsStore store,
        Version currentVersion,
        Action<string>? log = null,
        bool startBackgroundTimer = true,
        Func<DateTimeOffset>? utcNow = null,
        HttpMessageHandler? handler = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _currentVersion = ReleaseUpdateChecker.NormalizeVersion(currentVersion ?? new Version(0, 0, 0, 0));
        _log = log;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _handler = handler;

        var initial = _store.Load();
        _availableRelease = ReleaseUpdateChecker.TryRestoreCachedAvailableRelease(initial, _currentVersion);

        if (startBackgroundTimer)
        {
            _timer = new Timer(_ => _ = CheckIfDueAsync(), null, InitialDelay, PollCadence);
        }
    }

    public ReleaseInfo? AvailableRelease
    {
        get { lock (_stateLock) return _availableRelease; }
    }

    public event Action<ReleaseInfo?>? AvailableReleaseChanged;

    public void OnCheckForUpdatesChanged(bool enabled)
    {
        if (_disposed)
            return;

        if (!enabled)
        {
            SetAvailableRelease(null);
            return;
        }

        var settings = _store.Load();
        var cached = ReleaseUpdateChecker.TryRestoreCachedAvailableRelease(settings, _currentVersion);
        if (cached is not null)
            SetAvailableRelease(cached);

        _ = CheckIfDueAsync();
    }

    public void DismissAvailableRelease()
    {
        if (_disposed)
            return;

        ReleaseInfo? current;
        lock (_stateLock) current = _availableRelease;
        if (current is null)
            return;

        _store.Update(s => s with { DismissedUpdateTag = current.TagName });
        SetAvailableRelease(null);
    }

    public Task<ReleaseCheckResult> CheckIfDueAsync(CancellationToken ct = default) =>
        RunCheckCoreAsync(manual: false, ct);

    public Task<ReleaseCheckResult> CheckNowAsync(CancellationToken ct = default) =>
        RunCheckCoreAsync(manual: true, ct);

    private async Task<ReleaseCheckResult> RunCheckCoreAsync(bool manual, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed))
            return new ReleaseCheckResult(ReleaseCheckStatus.Skipped, null, null, "Disposed.");

        CancellationTokenSource? linked = null;
        bool gateAcquired = false;
        try
        {
            try
            {
                linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, ct);
            }
            catch (ObjectDisposedException)
            {
                return new ReleaseCheckResult(ReleaseCheckStatus.Skipped, null, null, "Disposed.");
            }

            var token = linked.Token;
            try
            {
                gateAcquired = await _checkGate.WaitAsync(0, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new ReleaseCheckResult(ReleaseCheckStatus.Skipped, null, null, "Cancelled.");
            }
            catch (ObjectDisposedException)
            {
                return new ReleaseCheckResult(ReleaseCheckStatus.Skipped, null, null, "Disposed.");
            }

            if (!gateAcquired)
                return new ReleaseCheckResult(ReleaseCheckStatus.Skipped, AvailableRelease, null, "Check already in progress.");

            if (Volatile.Read(ref _disposed))
                return new ReleaseCheckResult(ReleaseCheckStatus.Skipped, null, null, "Disposed.");

            var settings = _store.Load();
            var now = _utcNow();
            if (!manual && !ReleaseUpdateChecker.IsCheckDue(settings, now))
                return new ReleaseCheckResult(ReleaseCheckStatus.Skipped, AvailableRelease, settings.LastReleaseETag);

            var requestEtag = manual ? null : settings.LastReleaseETag;
            var result = await ReleaseUpdateChecker.CheckLatestAsync(
                _currentVersion, requestEtag, _handler, token).ConfigureAwait(false);

            if (Volatile.Read(ref _disposed))
                return new ReleaseCheckResult(ReleaseCheckStatus.Skipped, null, result.ETag, "Disposed.");

            if (result.Status == ReleaseCheckStatus.UpdateAvailable && result.Latest is { } latest)
            {
                var updated = _store.Update(s => s with
                {
                    LastUpdateCheckUtc = now,
                    LastReleaseETag = result.ETag,
                    LastKnownReleaseTag = latest.TagName,
                    LastKnownReleaseUrl = latest.ReleaseUrl,
                    DismissedUpdateTag = manual && string.Equals(s.DismissedUpdateTag, latest.TagName, StringComparison.OrdinalIgnoreCase)
                        ? null
                        : s.DismissedUpdateTag,
                });

                var shouldNotify = manual || (updated.CheckForUpdates && ReleaseUpdateChecker.ShouldNotify(latest, updated.DismissedUpdateTag));
                SetAvailableRelease(shouldNotify ? latest : null);
                _log?.Invoke($"  update      new release available: {latest.TagName} ({latest.ReleaseUrl})");
            }
            else if (result.Status == ReleaseCheckStatus.UpToDate)
            {
                _store.Update(s => s with
                {
                    LastUpdateCheckUtc = now,
                    LastReleaseETag = result.ETag,
                    LastKnownReleaseTag = result.Latest?.TagName ?? s.LastKnownReleaseTag,
                    LastKnownReleaseUrl = result.Latest?.ReleaseUrl ?? s.LastKnownReleaseUrl,
                });
                SetAvailableRelease(null);
            }
            else if (result.Status == ReleaseCheckStatus.NotModified)
            {
                var updated = _store.Update(s => s with
                {
                    LastUpdateCheckUtc = now,
                    LastReleaseETag = result.ETag ?? s.LastReleaseETag,
                });
                var restored = ReleaseUpdateChecker.TryRestoreCachedAvailableRelease(updated, _currentVersion);
                SetAvailableRelease(restored);
            }
            else if (result.Status == ReleaseCheckStatus.Failed)
            {
                _log?.Invoke($"  update      release check failed: {result.ErrorMessage}");
            }

            return result;
        }
        finally
        {
            if (gateAcquired)
            {
                try { _checkGate.Release(); } catch (ObjectDisposedException) { }
            }
            linked?.Dispose();
        }
    }

    private void SetAvailableRelease(ReleaseInfo? next)
    {
        bool changed;
        lock (_stateLock)
        {
            changed = !Equals(_availableRelease, next);
            _availableRelease = next;
        }
        if (changed)
            AvailableReleaseChanged?.Invoke(next);
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _disposed))
            return;
        Volatile.Write(ref _disposed, true);
        _timer?.Dispose();
        try { _disposeCts.Cancel(); } catch { }
        // Wait briefly for any in-flight check to unwind before disposing _disposeCts / _checkGate.
        bool acquired = false;
        try { acquired = _checkGate.Wait(200); } catch (ObjectDisposedException) { }
        try { _disposeCts.Dispose(); } catch { }
        if (acquired)
        {
            try { _checkGate.Release(); } catch (ObjectDisposedException) { }
            try { _checkGate.Dispose(); } catch { }
        }
    }
}
