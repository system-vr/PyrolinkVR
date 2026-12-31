using System.Net;
using System.Security.Cryptography;
using PyrolinkVR.Transport;
using Xunit;

namespace PyrolinkVR.Transport.Tests;

public class PairingStoreTests
{
    [Fact]
    public void Approve_persists_across_reload_and_integrates_with_DiscoveryListener()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"pyrolink_pair_{Guid.NewGuid():N}.json");
        try
        {
            var store = new PairingStore(tempFile);
            var headsetKeys = SessionCrypto.GenerateKeyPair();
            var headsetId = SHA256.HashData(headsetKeys.PublicKey);

            Assert.False(store.IsApproved(headsetId));

            var streamerKeys = SessionCrypto.GenerateKeyPair();
            var streamerId = SHA256.HashData(streamerKeys.PublicKey);
            var inbound = new Queue<(IPEndPoint, byte[])>();
            var outbound = new List<(IPEndPoint To, byte[] Data)>();

            using var listener = new DiscoveryListener(
                streamerId,
                streamerKeys.PublicKey,
                "PC-HOST",
                1,
                (out IPEndPoint? from, out ReadOnlyMemory<byte> data) =>
                {
                    if (inbound.Count == 0) { from = null; data = default; return false; }
                    var item = inbound.Dequeue();
                    from = item.Item1;
                    data = item.Item2;
                    return true;
                },
                (bytes, to) => outbound.Add((to, bytes.ToArray())),
                approve: store.IsApproved);

            DiscoveryPayload? prompted = null;
            listener.PairRequested += req => prompted = req;

            // Unknown headset asks to pair -> raises PairRequested (no auto-accept).
            var reqBuf = new byte[DiscoveryMessage.MaxSize];
            var reqLen = DiscoveryMessage.Write(reqBuf, DiscoveryMessageType.PairRequest, 1, headsetId, "Quest 3", headsetKeys.PublicKey);
            var headsetEp = new IPEndPoint(IPAddress.Parse("192.168.1.55"), 40210);
            inbound.Enqueue((headsetEp, reqBuf[..reqLen]));
            listener.Poll();

            Assert.NotNull(prompted);
            Assert.Empty(outbound);

            // User approves -> listener sends PairAccepted + store persists record.
            store.Approve(prompted!.DeviceId, prompted.Name);
            Assert.True(listener.Approve(prompted.DeviceId));
            Assert.Single(outbound);
            var accepted = DiscoveryMessage.TryParse(outbound[0].Data);
            Assert.NotNull(accepted);
            Assert.Equal(DiscoveryMessageType.PairAccepted, accepted!.Type);

            // Reload from disk -> headset is remembered -> next PairRequest gets WelcomeBack without prompting.
            var reloaded = new PairingStore(tempFile);
            Assert.True(reloaded.IsApproved(headsetId));
            prompted = null;
            outbound.Clear();
            using var listener2 = new DiscoveryListener(
                streamerId, streamerKeys.PublicKey, "PC-HOST", 1,
                (out IPEndPoint? from, out ReadOnlyMemory<byte> data) =>
                {
                    if (inbound.Count == 0) { from = null; data = default; return false; }
                    var item = inbound.Dequeue(); from = item.Item1; data = item.Item2; return true;
                },
                (bytes, to) => outbound.Add((to, bytes.ToArray())),
                approve: reloaded.IsApproved);
            listener2.PairRequested += req => prompted = req;
            inbound.Enqueue((headsetEp, reqBuf[..reqLen]));
            listener2.Poll();

            Assert.Null(prompted);
            Assert.Single(outbound);
            Assert.Equal(DiscoveryMessageType.WelcomeBack, DiscoveryMessage.TryParse(outbound[0].Data)!.Type);

            // Revoke works.
            Assert.True(reloaded.Revoke(Convert.ToBase64String(headsetId)));
            Assert.False(reloaded.IsApproved(headsetId));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
            if (File.Exists(tempFile + ".bak")) File.Delete(tempFile + ".bak");
            if (File.Exists(tempFile + ".tmp")) File.Delete(tempFile + ".tmp");
        }
    }

    [Fact]
    public void Load_recovers_approved_devices_from_backup_when_primary_is_corrupt()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"pyrolink_pair_bak_{Guid.NewGuid():N}.json");
        try
        {
            var store = new PairingStore(tempFile);
            var k1 = SessionCrypto.GenerateKeyPair();
            var id1 = SHA256.HashData(k1.PublicKey);
            var k2 = SessionCrypto.GenerateKeyPair();
            var id2 = SHA256.HashData(k2.PublicKey);

            // Two saves ensure the first approved record is snapshotted into .bak.
            store.Approve(id1, "Quest 3");
            store.Approve(id2, "Play For Dream MR");
            Assert.True(File.Exists(tempFile + ".bak"));

            // Simulate a truncated / corrupt primary file after power loss.
            File.WriteAllText(tempFile, "{corrupt");

            var recovered = new PairingStore(tempFile);
            Assert.True(recovered.IsApproved(id1));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
            if (File.Exists(tempFile + ".bak")) File.Delete(tempFile + ".bak");
            if (File.Exists(tempFile + ".tmp")) File.Delete(tempFile + ".tmp");
        }
    }
}
