using System.Runtime.InteropServices;

namespace PyrolinkVR.Codec.Bench;

/// <summary>
/// Locates the built native codec for the bench, the same way the test suite does.
/// </summary>
/// <remarks>
/// The DLL lives in a build tree rather than beside the executable, so the bench
/// installs a <see cref="DllImportResolver"/> on the codec assembly instead of
/// copying the binary around. Exit code 2 means "not built", which CI and scripts
/// can treat as skip rather than failure.
/// </remarks>
public static class NativeCodecLocator
{
    private const string DllName = "libpyrowave-shared-0.dll";

    private static readonly Lazy<string?> DllPath = new(FindDll);

    /// <summary>Full path to the built DLL, or null when it has not been built.</summary>
    public static string? Path => DllPath.Value;

    public static bool IsAvailable => DllPath.Value is not null;

    private static string? FindDll()
    {
        var repo = FindRepoRoot();
        if (repo is null)
            return null;

        var outDir = System.IO.Path.Combine(repo, "codec", "build", "stage", "pyrowave", "out-ninja");
        if (!Directory.Exists(outDir))
            return null;

        var dll = Directory.EnumerateFiles(outDir, DllName, SearchOption.AllDirectories).FirstOrDefault();
        if (dll is null)
            return null;

        NativeLibrary.SetDllImportResolver(typeof(CodecDevice).Assembly, Resolve);
        return dll;
    }

    private static IntPtr Resolve(string name, System.Reflection.Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != "libpyrowave-shared-0" || DllPath.Value is null)
            return IntPtr.Zero;
        return NativeLibrary.Load(DllPath.Value);
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(System.IO.Path.Combine(dir.FullName, "PyrolinkVR.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}