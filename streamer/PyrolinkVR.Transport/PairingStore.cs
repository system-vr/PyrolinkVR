using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PyrolinkVR.Transport;

/// <summary>
/// Persisted record of an approved headset identity for Trust-On-First-Use (TOFU) pairing.
/// Keyed by Base64(SHA-256(publicKey)) == <see cref="DiscoveryMessage"/> DeviceId.
/// </summary>
public sealed record ApprovedDeviceRecord(
    string DeviceIdBase64,
    string Name,
    string FingerprintHex,
    DateTimeOffset FirstApprovedUtc,
    DateTimeOffset LastSeenUtc,
    string? PublicKeyBase64 = null);

/// <summary>
/// Thread-safe JSON persistence for approved headsets (<c>%LOCALAPPDATA%\PyrolinkVR\approved_devices.json</c>).
/// Integrates directly with <see cref="DiscoveryListener"/>'s approval delegate.
/// </summary>
public sealed class PairingStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _filePath;
    private readonly object _lock = new();
    private readonly Dictionary<string, ApprovedDeviceRecord> _records = new(StringComparer.Ordinal);

    public string FilePath => _filePath;

    public PairingStore(string? filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? DefaultFilePath()
            : filePath;
        Load();
    }

    public static string DefaultFilePath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PyrolinkVR",
        "approved_devices.json");

    /// <summary>Short readable fingerprint formatted as uppercase hex blocks (for pairing confirmation dialogs).</summary>
    public static string FormatFingerprintHex(ReadOnlySpan<byte> deviceIdOrPublicKey)
    {
        var hash = deviceIdOrPublicKey.Length == DiscoveryMessage.DeviceIdSize
            ? deviceIdOrPublicKey
            : SHA256.HashData(deviceIdOrPublicKey);
        return Convert.ToHexString(hash[..8]);
    }

    public static string ComputeDeviceId(ReadOnlySpan<byte> ed25519PublicKey)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(ed25519PublicKey, hash);
        return Convert.ToBase64String(hash);
    }

    public bool TryGetApprovedPublicKey(string deviceIdBase64, out byte[] publicKey)
    {
        publicKey = [];
        if (string.IsNullOrWhiteSpace(deviceIdBase64)) return false;
        lock (_lock)
        {
            if (!_records.TryGetValue(deviceIdBase64, out var record) ||
                string.IsNullOrWhiteSpace(record.PublicKeyBase64))
            {
                return false;
            }

            try
            {
                var decoded = Convert.FromBase64String(record.PublicKeyBase64);
                if (decoded.Length != 32) return false;
                publicKey = decoded;
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }
    }

    public bool IsApproved(ReadOnlySpan<byte> deviceId)
    {
        if (deviceId.Length != DiscoveryMessage.DeviceIdSize) return false;
        return IsApproved(Convert.ToBase64String(deviceId));
    }

    public bool IsApproved(string deviceIdBase64)
    {
        if (string.IsNullOrWhiteSpace(deviceIdBase64)) return false;
        lock (_lock)
        {
            if (!_records.TryGetValue(deviceIdBase64, out var existing))
                return false;
            _records[deviceIdBase64] = existing with { LastSeenUtc = DateTimeOffset.UtcNow };
            return true;
        }
    }

    public ApprovedDeviceRecord Approve(ReadOnlySpan<byte> deviceId, string name)
    {
        if (deviceId.Length != DiscoveryMessage.DeviceIdSize)
            throw new ArgumentException("deviceId must be 32 bytes", nameof(deviceId));
        var b64 = Convert.ToBase64String(deviceId);
        var fp = FormatFingerprintHex(deviceId);
        var now = DateTimeOffset.UtcNow;
        var cleanName = string.IsNullOrWhiteSpace(name) ? "Unknown Headset" : name.Trim();

        lock (_lock)
        {
            var record = _records.TryGetValue(b64, out var prev)
                ? prev with { Name = cleanName, LastSeenUtc = now }
                : new ApprovedDeviceRecord(b64, cleanName, fp, now, now);
            _records[b64] = record;
            SaveLocked();
            return record;
        }
    }

    public ApprovedDeviceRecord Approve(string deviceIdBase64, string name, ReadOnlySpan<byte> ed25519PublicKey)
    {
        if (ed25519PublicKey.Length != 32)
            throw new ArgumentException("ed25519PublicKey must be 32 bytes", nameof(ed25519PublicKey));
        var fp = FormatFingerprintHex(ed25519PublicKey);
        var pubB64 = Convert.ToBase64String(ed25519PublicKey);
        var now = DateTimeOffset.UtcNow;
        var cleanName = string.IsNullOrWhiteSpace(name) ? "Unknown Headset" : name.Trim();

        lock (_lock)
        {
            var record = _records.TryGetValue(deviceIdBase64, out var prev)
                ? prev with { Name = cleanName, LastSeenUtc = now, PublicKeyBase64 = pubB64 }
                : new ApprovedDeviceRecord(deviceIdBase64, cleanName, fp, now, now, pubB64);
            _records[deviceIdBase64] = record;
            SaveLocked();
            return record;
        }
    }

    public bool Revoke(string deviceIdBase64)
    {
        if (string.IsNullOrWhiteSpace(deviceIdBase64)) return false;
        lock (_lock)
        {
            if (!_records.Remove(deviceIdBase64)) return false;
            SaveLocked();
            return true;
        }
    }

    public IReadOnlyList<ApprovedDeviceRecord> ListApproved()
    {
        lock (_lock)
        {
            return _records.Values.OrderByDescending(r => r.LastSeenUtc).ToArray();
        }
    }

    public void Reload() => Load();

    private bool TryLoadFromFileLocked(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            var json = File.ReadAllText(path);
            var items = JsonSerializer.Deserialize<List<ApprovedDeviceRecord>>(json, JsonOptions);
            if (items is null) return false;
            foreach (var item in items)
            {
                if (!string.IsNullOrWhiteSpace(item.DeviceIdBase64))
                    _records[item.DeviceIdBase64] = item;
            }
            return true;
        }
        catch
        {
            _records.Clear();
            return false;
        }
    }

    private void Load()
    {
        lock (_lock)
        {
            _records.Clear();
            if (TryLoadFromFileLocked(_filePath))
                return;
            // Fall back to the last known-good backup if the primary file was truncated on crash/power loss.
            _ = TryLoadFromFileLocked(_filePath + ".bak");
        }
    }

    private void SaveLocked()
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = _filePath + ".tmp";
        var bak = _filePath + ".bak";
        var json = JsonSerializer.Serialize(_records.Values.OrderBy(r => r.FirstApprovedUtc).ToList(), JsonOptions);
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
        {
            writer.Write(json);
            writer.Flush();
            fs.Flush(flushToDisk: true);
        }
        if (File.Exists(_filePath))
        {
            File.Replace(tmp, _filePath, bak, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(tmp, _filePath, overwrite: true);
        }
    }
}
