using System.Diagnostics;
using System.Text.RegularExpressions;
using PyrolinkVR.Platform;

namespace PyrolinkVR.Encode;

/// <summary>A Steam game discovered from local libraryfolders.vdf + appmanifest_*.acf files.</summary>
public readonly record struct SteamGameEntry(
    int AppId,
    string Name,
    long SizeOnDiskBytes);

/// <summary>
/// Discovers installed Steam games from VDF/ACF manifests and launches them via <c>steam://rungameid/</c>.
/// Pure parsing helpers keep unit tests deterministic without requiring Steam installed.
/// </summary>
public static partial class SteamGameLibrary
{
    private static readonly HashSet<int> IgnoredToolAppIds =
    [
        250820,  // SteamVR
        228980,  // Steamworks Common Redistributables
        1070560, // Steam Linux Runtime
        1391110,
        1493710, // Proton Experimental
    ];

    public static IReadOnlyList<SteamGameEntry> DiscoverInstalledGames()
    {
        var roots = FindSteamLibraryPaths();
        var games = new Dictionary<int, SteamGameEntry>();
        foreach (var root in roots)
        {
            var steamApps = Path.Combine(root, "steamapps");
            if (!Directory.Exists(steamApps)) continue;
            foreach (var acfPath in Directory.EnumerateFiles(steamApps, "appmanifest_*.acf"))
            {
                try
                {
                    if (TryParseAppManifest(File.ReadAllText(acfPath), out var entry) &&
                        !IgnoredToolAppIds.Contains(entry.AppId) &&
                        !entry.Name.Contains("Proton", StringComparison.OrdinalIgnoreCase) &&
                        !entry.Name.Contains("Steam Linux Runtime", StringComparison.OrdinalIgnoreCase))
                    {
                        games[entry.AppId] = entry;
                    }
                }
                catch
                {
                }
            }
        }
        return games.Values.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool LaunchGame(int appId, out string? error)
    {
        error = null;
        if (appId <= 0)
        {
            error = "invalid Steam AppId";
            return false;
        }
        try
        {
            Process.Start(new ProcessStartInfo($"steam://rungameid/{appId}") { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static IReadOnlyList<string> FindSteamLibraryPaths() =>
        SteamLocator.FindLibraryRoots();

    public static IReadOnlyList<string> ParseVdfLibraryPaths(string vdfContent) =>
        SteamLocator.ParseVdfLibraryPaths(vdfContent);

    public static bool TryParseAppManifest(string acfContent, out SteamGameEntry entry)
    {
        entry = default;
        if (string.IsNullOrWhiteSpace(acfContent)) return false;

        var idMatch = AppIdKvRegex().Match(acfContent);
        var nameMatch = NameKvRegex().Match(acfContent);
        if (!idMatch.Success || !nameMatch.Success) return false;
        if (!int.TryParse(idMatch.Groups[1].Value, out var appId) || appId <= 0) return false;

        long size = 0;
        var sizeMatch = SizeOnDiskKvRegex().Match(acfContent);
        if (sizeMatch.Success)
            long.TryParse(sizeMatch.Groups[1].Value, out size);

        entry = new SteamGameEntry(appId, nameMatch.Groups[1].Value.Trim(), size);
        return true;
    }

    [GeneratedRegex(@"""path""\s+""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex PathKvRegex();

    [GeneratedRegex(@"""appid""\s+""(\d+)""", RegexOptions.IgnoreCase)]
    private static partial Regex AppIdKvRegex();

    [GeneratedRegex(@"""name""\s+""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex NameKvRegex();

    [GeneratedRegex(@"""SizeOnDisk""\s+""(\d+)""", RegexOptions.IgnoreCase)]
    private static partial Regex SizeOnDiskKvRegex();
}
