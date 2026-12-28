using System.Net;
using System.Net.Http.Headers;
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
    string? Title = null);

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

            var info = new ReleaseInfo(tagName, latestVersion, safeUrl, title);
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

    public static async Task<ReleaseCheckResult> CheckLatestAsync(
        Version currentVersion,
        string? etag = null,
        HttpMessageHandler? handler = null,
        CancellationToken ct = default)
    {
        var normCurrent = NormalizeVersion(currentVersion);
        using var client = handler is not null
            ? new HttpClient(handler, disposeHandler: false)
            : new HttpClient();
        client.Timeout = RequestTimeout;

        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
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
