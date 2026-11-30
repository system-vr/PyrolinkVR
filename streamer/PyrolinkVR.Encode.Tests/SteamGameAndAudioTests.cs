using System.Buffers.Binary;
using PyrolinkVR.Encode;
using PyrolinkVR.Platform;
using PyrolinkVR.Protocol;
using PyrolinkVR.Transport;
using Xunit;

namespace PyrolinkVR.BringUp.Tests;

public class SteamGameAndAudioTests
{
    [Fact]
    public void SteamGameLibrary_parses_vdf_and_acf_manifests()
    {
        const string vdf = """
            "libraryfolders"
            {
                "0"
                {
                    "path"      "C:\\Program Files (x86)\\Steam"
                    "label"     ""
                }
                "1"
                {
                    "path"      "D:\\SteamLibrary"
                }
            }
            """;
        var paths = SteamGameLibrary.ParseVdfLibraryPaths(vdf);
        Assert.Equal(2, paths.Count);
        Assert.Equal(@"C:\Program Files (x86)\Steam", paths[0]);
        Assert.Equal(@"D:\SteamLibrary", paths[1]);

        const string acf = """
            "AppState"
            {
                "appid"     "546560"
                "name"      "Half-Life: Alyx"
                "SizeOnDisk" "72315463218"
            }
            """;
        Assert.True(SteamGameLibrary.TryParseAppManifest(acf, out var entry));
        Assert.Equal(546560, entry.AppId);
        Assert.Equal("Half-Life: Alyx", entry.Name);
        Assert.Equal(72315463218L, entry.SizeOnDiskBytes);
    }

    [Fact]
    public void WasapiAudioDevices_detects_virtual_microphone_endpoints()
    {
        Assert.True(WasapiAudioDevices.LooksLikeVirtualMicEndpoint("Speakers (Steam Streaming Microphone)"));
        Assert.True(WasapiAudioDevices.LooksLikeVirtualMicEndpoint("CABLE Input (VB-Audio Virtual Cable)"));
        Assert.False(WasapiAudioDevices.LooksLikeVirtualMicEndpoint("Headphones (Realtek High Definition Audio)"));
    }

    [Fact]
    public void TrackingReceiver_forwards_client_mic_audio_packets()
    {
        var keysA = SessionCrypto.GenerateKeyPair();
        var keysB = SessionCrypto.GenerateKeyPair();
        var clientKeys = SessionCrypto.DeriveKeys(keysA.PrivateKey, keysB.PublicKey, keysA.PublicKey, 1, SessionRole.Client);
        var hostKeys = SessionCrypto.DeriveKeys(keysB.PrivateKey, keysA.PublicKey, keysB.PublicKey, 1, SessionRole.Streamer);

        var sender = new DatagramCodec(new SecureSession(clientKeys, 1));
        var receiver = new TrackingReceiver(new DatagramCodec(new SecureSession(hostKeys, 1)));

        var audioPayload = new byte[8 + 960];
        BinaryPrimitives.WriteUInt32LittleEndian(audioPayload, 48000);
        BinaryPrimitives.WriteUInt16LittleEndian(audioPayload.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(audioPayload.AsSpan(6), 1);
        audioPayload[8] = 0x42;

        var dgram = new byte[DatagramHeader.Size + audioPayload.Length + SessionCrypto.TagSize];
        var len = sender.SingleFragmented(audioPayload, Channel.Audio, 1, dgram);

        byte[]? captured = null;
        receiver.Receive(dgram.AsSpan(0, len), 0, onPing: null, onAudio: pkt => captured = pkt.ToArray());

        Assert.NotNull(captured);
        Assert.Equal(audioPayload.Length, captured!.Length);
        Assert.Equal(0x42, captured[8]);
    }
}
