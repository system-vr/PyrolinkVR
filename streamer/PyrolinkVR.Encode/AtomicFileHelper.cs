using System.Text;

namespace PyrolinkVR.Encode;

public static class AtomicFileHelper
{
    public static void WriteAllTextAtomic(string path, string content)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tmpPath = path + ".tmp";
        string bakPath = path + ".bak";

        using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
        {
            writer.Write(content);
            writer.Flush();
            fs.Flush(flushToDisk: true);
        }

        if (File.Exists(path))
        {
            File.Replace(tmpPath, path, bakPath, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(tmpPath, path, overwrite: true);
        }
    }

    public static T? ReadJsonWithBackupFallback<T>(string path, Func<string, T?> deserialize, Action<string>? logWarn = null)
    {
        if (File.Exists(path))
        {
            try
            {
                return deserialize(File.ReadAllText(path));
            }
            catch (Exception ex)
            {
                logWarn?.Invoke($"Primary config '{path}' is corrupt ({ex.Message}); attempting .bak recovery.");
            }
        }

        string bakPath = path + ".bak";
        if (File.Exists(bakPath))
        {
            try
            {
                return deserialize(File.ReadAllText(bakPath));
            }
            catch (Exception ex)
            {
                logWarn?.Invoke($"Backup config '{bakPath}' is also corrupt ({ex.Message}); falling back to defaults.");
            }
        }

        return default;
    }
}
