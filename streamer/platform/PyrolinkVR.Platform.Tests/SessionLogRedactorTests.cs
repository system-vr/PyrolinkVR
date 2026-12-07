using PyrolinkVR.Platform;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

public sealed class SessionLogRedactorTests
{
    [Fact]
    public void Redact_ReplacesTheWindowsAccountName()
    {
        var redacted = SessionLogRedactor.Redact(@"C:\Users\alice\AppData\Local\PyrolinkVR\logs\streamer.log");
        Assert.DoesNotContain("alice", redacted);
        Assert.Contains(@"C:\Users\<user>\", redacted);
    }

    [Fact]
    public void Redact_ReplacesTheLinuxHomeDirectory()
    {
        var redacted = SessionLogRedactor.Redact("/home/alice/.local/share/pyrolinkvr/opt/driver");
        Assert.DoesNotContain("alice", redacted);
        Assert.Contains("/home/<user>/", redacted);
    }

    [Fact]
    public void Redact_KeepsTheLanPrefixOfAnIpv4Address()
    {
        var redacted = SessionLogRedactor.Redact("  connect     UDP 192.168.1.42:9944");
        Assert.DoesNotContain("1.42", redacted);
        Assert.Contains("192.168.x.x:9944", redacted);
    }

    [Fact]
    public void Redact_ReplacesMacAddresses()
    {
        var redacted = SessionLogRedactor.Redact("adapter 3c:52:82:11:aa:bb up");
        Assert.DoesNotContain("3c:52:82:11:aa:bb", redacted);
        Assert.Contains("<mac>", redacted);
    }

    [Fact]
    public void Redact_ReplacesSteamAccountIds()
    {
        var redacted = SessionLogRedactor.Redact(@"D:\Steam\userdata\76561198012345678\config");
        Assert.DoesNotContain("76561198012345678", redacted);
        Assert.Contains("<steamid>", redacted);
    }

    [Fact]
    public void Redact_LeavesTimestampsAlone()
    {
        const string line = "Wed Nov 25 19:00:00 2026.100 - Initializing vrserver";
        Assert.Equal(line, SessionLogRedactor.Redact(line));
    }

    [Fact]
    public void Redact_LeavesOrdinaryTextAlone()
    {
        const string line = "  streaming 3664x1920 at 90 Hz, cap 150 Mbps";
        Assert.Equal(line, SessionLogRedactor.Redact(line));
    }

    [Fact]
    public void Redact_HandlesNullAndEmpty()
    {
        Assert.Equal(string.Empty, SessionLogRedactor.Redact(null));
        Assert.Equal(string.Empty, SessionLogRedactor.Redact(string.Empty));
    }

    [Theory]
    [InlineData("Version 1.2.3.4", "Version 1.2.3.4")]
    [InlineData("version 1.2.3.4", "version 1.2.3.4")]
    [InlineData("192.168.1.42", "192.168.x.x")]
    public void Redact_PreservesVersionsAndRedactsIpv4(string input, string expected)
    {
        Assert.Equal(expected, SessionLogRedactor.Redact(input));
    }
}
