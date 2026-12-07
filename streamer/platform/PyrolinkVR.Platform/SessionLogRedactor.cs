using System.Text.RegularExpressions;

namespace PyrolinkVR.Platform;

/// <summary>
/// Removes the identifying details that end up in a log by accident before a bundle is
/// attached to a public issue.
/// </summary>
/// <remarks>
/// <para>
/// A session log is full of things that are useful to a maintainer and useless to everyone
/// else: the LAN address the headset connected from, the account name in a Steam path, the
/// headset serial. None of it is needed to diagnose a stutter, and all of it is the kind of
/// thing a user does not expect to publish when they are told to "attach your logs".
/// </para>
/// <para>
/// Redaction is deliberately conservative: it replaces the identifying part and keeps the
/// shape, so <c>192.168.1.42</c> becomes <c>192.168.x.x</c> and a maintainer can still tell
/// a LAN address from a loopback one. Over-redacting would make the bundle useless, which
/// is the failure mode that matters here.
/// </para>
/// </remarks>
public static class SessionLogRedactor
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(2);

    // Ordered: the more specific patterns run first so a later, broader one cannot eat
    // part of a match and leave a fragment behind.
    private static readonly (Regex Pattern, string Replacement)[] Rules =
    [
        // Windows profile paths: keep the drive and the "Users" segment, drop the account.
        (new Regex(@"(?i)\b([A-Z]:\\Users\\)[^\\\s""']+", RegexOptions.Compiled, MatchTimeout),
            "$1<user>"),

        // Linux and macOS home directories.
        (new Regex(@"(?i)(?<=^|[\s""'=(])/home/[^/\s""']+", RegexOptions.Compiled, MatchTimeout),
            "/home/<user>"),
        (new Regex(@"(?i)(?<=^|[\s""'=(])/Users/[^/\s""']+", RegexOptions.Compiled, MatchTimeout),
            "/Users/<user>"),

        // Steam account ids appear in library paths and in vrserver.txt.
        (new Regex(@"\b7656119\d{10}\b", RegexOptions.Compiled, MatchTimeout),
            "<steamid>"),

        // MAC addresses, before the IPv6 rule (which would otherwise match the groups).
        (new Regex(@"\b(?:[0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}\b", RegexOptions.Compiled, MatchTimeout),
            "<mac>"),

        // IPv4: keep the first two octets so a LAN address is still recognisable as one;
        // skip version strings like v1.2.3.4 or "version 1.2.3.4" / "Version 1.2.3.4".
        (new Regex(@"(?<![vV]ersion\s)\b(\d{1,3}\.\d{1,3})\.\d{1,3}\.\d{1,3}\b", RegexOptions.Compiled, MatchTimeout),
            "$1.x.x"),

        // IPv6, including the compressed forms. Requires at least two colons and at least
        // one hex letter, so it cannot match a bare "19:00:00" timestamp or a MAC address
        // that the rule above already handled.
        (new Regex(@"\b(?=[0-9A-Fa-f:]*[A-Fa-f])(?:[0-9A-Fa-f]{0,4}:){2,7}[0-9A-Fa-f]{0,4}\b", RegexOptions.Compiled, MatchTimeout),
            "<ipv6>"),
    ];

    /// <summary>Returns <paramref name="text"/> with identifying details replaced.</summary>
    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;

        var result = text;
        foreach (var (pattern, replacement) in Rules)
        {
            try
            {
                result = pattern.Replace(result, replacement);
            }
            catch (RegexMatchTimeoutException)
            {
                // A pathological line is not worth failing a bug report over; leave it as-is.
            }
        }
        return result;
    }
}
