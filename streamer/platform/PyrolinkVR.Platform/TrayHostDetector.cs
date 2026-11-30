using Tmds.DBus.Protocol;

namespace PyrolinkVR.Platform;

/// <summary>
/// Checks whether the current Linux desktop session hosts a StatusNotifierWatcher
/// (<c>org.kde.StatusNotifierWatcher</c>), which is what Avalonia's Linux <c>TrayIcon</c>
/// registers with.
/// </summary>
public static class TrayHostDetector
{
    private const string WatcherName = "org.kde.StatusNotifierWatcher";

    /// <summary>
    /// Returns true on Windows/macOS, and on Linux when a StatusNotifierWatcher owner
    /// is present on the D-Bus session bus (allowing tray-only mode to stay visible).
    /// </summary>
    public static bool IsTrayHostAvailable(int timeoutMs = 1500)
    {
        if (!OperatingSystem.IsLinux())
            return true;

        var busAddress = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        if (string.IsNullOrWhiteSpace(busAddress))
            return false;

        try
        {
            return ProbeAsync(timeoutMs).GetAwaiter().GetResult();
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> ProbeAsync(int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        using var conn = new Connection(Address.Session!);
        await conn.ConnectAsync().AsTask().WaitAsync(cts.Token).ConfigureAwait(false);

        var writer = conn.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: "org.freedesktop.DBus",
            path: "/org/freedesktop/DBus",
            @interface: "org.freedesktop.DBus",
            signature: "s",
            member: "NameHasOwner");
        writer.WriteString(WatcherName);

        return await conn.CallMethodAsync(
            writer.CreateMessage(),
            static (msg, _) => msg.GetBodyReader().ReadBool(),
            null).WaitAsync(cts.Token).ConfigureAwait(false);
    }
}
