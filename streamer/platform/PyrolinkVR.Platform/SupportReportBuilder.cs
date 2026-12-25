using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PyrolinkVR.Platform;

/// <summary>
/// Builds concise, redacted Markdown diagnostic summaries and pre-filled GitHub Issue URLs
/// so users can share actionable bug reports in one click (for GitHub, Discord, or Reddit).
/// </summary>
public static class SupportReportBuilder
{
    public const string GitHubNewIssueBaseUrl = "https://github.com/system-vr/PyrolinkVR/issues/new";
    public const string BugReportTemplateName = "bug_report.yml";
    public const int MaxUrlLength = 1900;

    /// <summary>
    /// Formats a clean, self-contained Markdown diagnostics block suitable for pasting directly
    /// into Discord, Reddit, or a GitHub issue.
    /// </summary>
    public static string BuildClipboardSummary(
        SessionLogBundle? bundle,
        SessionHealthReport? health,
        string? appVersion = null,
        string? osDescription = null,
        string? zipPath = null)
    {
        var sb = new StringBuilder();
        var ver = string.IsNullOrWhiteSpace(appVersion) ? "unknown" : appVersion.Trim();
        var os = string.IsNullOrWhiteSpace(osDescription) ? RuntimeInformation.OSDescription.Trim() : osDescription.Trim();
        var summary = health?.Summary;

        sb.AppendLine("### PyrolinkVR Diagnostics");
        sb.AppendLine($"- **Version:** {ver} ({os})");
        if (!string.IsNullOrWhiteSpace(summary?.HeadsetName))
        {
            var hzPart = summary.RefreshHz is > 0 ? $" @ {summary.RefreshHz} Hz" : string.Empty;
            sb.AppendLine($"- **Headset:** {summary.HeadsetName}{hzPart}");
        }
        if (bundle is not null)
        {
            var kind = bundle.IsSnapshot ? "live snapshot" : "final";
            sb.AppendLine($"- **Session:** `{bundle.SessionId}` ({kind})");
        }

        var visuals = summary?.ToVisualsLine();
        if (!string.IsNullOrWhiteSpace(visuals))
            sb.AppendLine($"- **Visuals:** {visuals}");

        var metrics = summary?.ToMetricsLine();
        if (!string.IsNullOrWhiteSpace(metrics))
            sb.AppendLine($"- **Performance:** {metrics}");

        if (health is not null)
        {
            sb.AppendLine($"- **Health:** {health.Overall} ({health.Findings.Count} finding(s))");
            foreach (var f in health.Findings)
                sb.AppendLine($"  - `[{f.Severity}/{f.Category}] {f.Code}`: {f.Title} — {f.Detail}");
        }

        if (!string.IsNullOrWhiteSpace(zipPath))
            sb.AppendLine($"- **Bundle Zip:** `{Path.GetFileName(zipPath)}` (auto-redacted: no usernames, IPs, or Steam IDs)");

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Builds a validated HTTPS GitHub new-issue URL targeting <c>bug_report.yml</c> with the
    /// <c>version</c> and <c>diagnostics</c> form fields pre-populated and safely length-capped.
    /// </summary>
    public static string BuildGitHubIssueUrl(
        SessionLogBundle? bundle,
        SessionHealthReport? health,
        string? appVersion = null,
        string? osDescription = null,
        string? zipPath = null)
    {
        var ver = string.IsNullOrWhiteSpace(appVersion) ? string.Empty : appVersion.Trim();
        var diagnostics = BuildClipboardSummary(bundle, health, appVersion, osDescription, zipPath);

        var prefix = $"{GitHubNewIssueBaseUrl}?template={Uri.EscapeDataString(BugReportTemplateName)}";
        if (!string.IsNullOrEmpty(ver))
            prefix += $"&version={Uri.EscapeDataString(ver)}";

        var diagPrefix = "&diagnostics=";
        var remaining = MaxUrlLength - prefix.Length - diagPrefix.Length;
        if (remaining <= 32)
            return prefix;

        var encodedDiag = Uri.EscapeDataString(diagnostics);
        if (encodedDiag.Length > remaining)
        {
            // Trim raw text until the percent-encoded payload fits comfortably within MaxUrlLength.
            const string suffix = "\n...(truncated; full summary copied to clipboard)";
            var maxRaw = Math.Max(0, diagnostics.Length - 40);
            while (maxRaw > 0)
            {
                var candidate = Uri.EscapeDataString(diagnostics[..maxRaw].TrimEnd() + suffix);
                if (candidate.Length <= remaining)
                {
                    encodedDiag = candidate;
                    break;
                }
                maxRaw = Math.Max(0, maxRaw - Math.Max(16, (candidate.Length - remaining) / 2));
            }
            if (encodedDiag.Length > remaining)
                encodedDiag = Uri.EscapeDataString("Full diagnostics copied to clipboard — paste here.");
        }

        return prefix + diagPrefix + encodedDiag;
    }

    /// <summary>
    /// Opens the system file manager with <paramref name="filePath"/> selected (on Windows via
    /// <c>explorer.exe /select</c>), or opens the parent directory on non-Windows platforms.
    /// </summary>
    public static bool RevealFileInFileManager(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        try
        {
            var fullPath = Path.GetFullPath(filePath);
            if (OperatingSystem.IsWindows())
            {
                if (File.Exists(fullPath) || Directory.Exists(fullPath))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"/select,\"{fullPath}\"",
                        UseShellExecute = true,
                    });
                    return true;
                }
            }

            var dir = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                return false;

            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true,
            });
            return true;
        }
        catch
        {
            return false;
        }
    }
}
