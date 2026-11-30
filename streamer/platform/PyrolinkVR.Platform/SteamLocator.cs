using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PyrolinkVR.Platform;

/// <summary>
/// Finds where Steam is installed on this machine.
/// </summary>
/// <remarks>
/// <para>
/// Steam records its install directory differently on every platform: a registry value on
/// Windows, a well-known directory on Linux, and a bundle path on macOS. That lookup used to
/// live in <c>SteamGameLibrary</c>, which meant the shared encode assembly carried a
/// <c>Microsoft.Win32.Registry</c> dependency and could not be built for Linux at all.
/// </para>
/// <para>
/// Only the <em>discovery</em> moved here. Parsing <c>libraryfolders.vdf</c> and
/// <c>appmanifest_*.acf</c> is pure text handling and stays where it is, so it remains
/// testable without Steam installed.
/// </para>
/// </remarks>
public static partial class SteamLocator
{
    /// <summary>
    /// The candidate Steam root directories, whether or not they exist.
    /// </summary>
    /// <remarks>
    /// Candidates rather than confirmed paths: the caller filters on
    /// <see cref="Directory.Exists"/> so a stale registry value or a leftover directory does
    /// not turn into a phantom library.
    /// </remarks>
    public static IReadOnlyList<string> FindRootCandidates()
    {
        var candidates = new List<string>();

        if (OperatingSystem.IsWindows())
            AddWindowsCandidates(candidates);
        else if (OperatingSystem.IsLinux())
            AddLinuxCandidates(candidates);
        else if (OperatingSystem.IsMacOS())
            AddMacCandidates(candidates);

        // The registry value and the Program Files fallback usually resolve to the same
        // directory, and the Linux layouts overlap too. Duplicates would make the caller
        // scan the same library twice.
        return candidates
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The Steam root directories that actually exist.
    /// </summary>
    public static IReadOnlyList<string> FindRoots() =>
        FindRootCandidates().Where(Directory.Exists).ToList();

    /// <summary>
    /// All existing Steam library root directories across discovered Steam installations and
    /// their <c>libraryfolders.vdf</c> entries.
    /// </summary>
    public static IReadOnlyList<string> FindLibraryRoots()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in FindRoots())
        {
            result.Add(root);
            var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) continue;
            try
            {
                foreach (var lib in ParseVdfLibraryPaths(File.ReadAllText(vdf)))
                {
                    if (Directory.Exists(lib)) result.Add(lib);
                }
            }
            catch
            {
            }
        }
        return result.ToList();
    }

    /// <summary>
    /// Parses <c>"path"</c> entries out of Steam's <c>libraryfolders.vdf</c> content.
    /// </summary>
    public static IReadOnlyList<string> ParseVdfLibraryPaths(string vdfContent)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(vdfContent)) return list;
        foreach (Match m in PathKvRegex().Matches(vdfContent))
        {
            var raw = m.Groups[1].Value.Replace(@"\\", @"\");
            if (!string.IsNullOrWhiteSpace(raw)) list.Add(raw);
        }
        return list;
    }

    [SupportedOSPlatform("windows")]
    private static void AddWindowsCandidates(List<string> candidates)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (key?.GetValue("SteamPath") is string regPath && !string.IsNullOrWhiteSpace(regPath))
                candidates.Add(regPath.Replace('/', Path.DirectorySeparatorChar));
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // A locked-down or redirected profile is not a reason to fail discovery; the
            // Program Files fallback below still finds a default install.
        }

        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrWhiteSpace(pf86))
            candidates.Add(Path.Combine(pf86, "Steam"));
    }

    private static void AddLinuxCandidates(List<string> candidates)
    {
        // The native package installs to /usr, but the tarball, symlinked ~/.steam/root, and
        // Flatpak layouts (including Bazzite/SteamOS) are common enough that checking only one
        // would miss real machines.
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            candidates.Add(Path.Combine(home, ".steam", "steam"));
            candidates.Add(Path.Combine(home, ".steam", "root"));
            candidates.Add(Path.Combine(home, ".local", "share", "Steam"));
            candidates.Add(Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"));
            candidates.Add(Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", "data", "Steam"));
        }

        candidates.Add("/usr/share/steam");
        candidates.Add("/usr/lib/steam");
    }

    private static void AddMacCandidates(List<string> candidates)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
            candidates.Add(Path.Combine(home, "Library", "Application Support", "Steam"));
    }

    [GeneratedRegex(@"""path""\s+""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex PathKvRegex();
}
