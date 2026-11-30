using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

// PC end of the on-device Wi-Fi measurement.
//
//   pyrolinkvr-netprobe --send <ip> [--port N] [--seconds S] [--mbps M] [--size B]
//   pyrolinkvr-netprobe --ladder --send <ip> [--seconds S] [--mbps M]
//   pyrolinkvr-netprobe --interfaces
//
// The headset side is the "Measure Wi-Fi" button in the probe APK: it listens on the
// same UDP port and reports loss, reordering, throughput and inter-arrival gaps on the
// headset screen. The wire format is a single little-endian uint32 sequence at offset 0
// followed by padding -- deliberately trivial, so the measurement cannot be confounded
// by a codec or a protocol bug.
//
// --ladder is the automatic headroom test: send one sustained flood at a high cap while
// the headset's "Auto Wi-Fi ladder" button measures short windows and walks the load to
// the link's clean capacity (the same cut-on-congestion / raise-when-clean law the final
// ABR loop uses). No manual rate stepping. The cap (--mbps, default 1000) only needs to be
// above the link ceiling; the headset finds the actual ceiling itself.

const int DefaultPort = 40400;
const int DefaultSeconds = 15;
const double DefaultMbps = 40.0;
const int DefaultPayload = 1400;

if (args.Contains("--interfaces"))
{
    Console.WriteLine("local IPv4 interfaces (the headset must be reachable from one of these):");
    foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
    {
        if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
        foreach (var ua in ni.GetIPProperties().UnicastAddresses)
        {
            if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                Console.WriteLine($"  {ua.Address,-16} {ni.Name} ({ni.NetworkInterfaceType})");
        }
    }
    return 0;
}

if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine("pyrolinkvr-netprobe --send <ip> [--port N] [--seconds S] [--mbps M] [--size B]");
    Console.WriteLine("pyrolinkvr-netprobe --ladder --send <ip> [--seconds S] [--mbps M]");
    Console.WriteLine("pyrolinkvr-netprobe --interfaces");
    Console.WriteLine();
    Console.WriteLine($"  --send     IP of the headset (default port {DefaultPort}, {DefaultSeconds} s, {DefaultMbps} Mbps, {DefaultPayload}-byte payloads)");
    Console.WriteLine("  --ladder   sustained flood for the headset's automatic ceiling search");
    Console.WriteLine("  --port     UDP port the probe APK is listening on");
    Console.WriteLine("  --seconds  how long to send (ladder default 60 s)");
    Console.WriteLine("  --mbps     target throughput; with --ladder, the cap (default 1000)");
    Console.WriteLine("  --size     payload bytes per datagram (the receiver accepts up to 2048)");
    Console.WriteLine("  --interfaces  list local IPv4 addresses to confirm the right network");
    return 0;
}

var ladder = args.Contains("--ladder");
string? target = null;
var port = DefaultPort;
var seconds = ladder ? 60 : DefaultSeconds;
// The ladder cap only needs to sit above the link ceiling so the receiver can probe up
// to it. 600 turned out to be the cap, not the ceiling (a 2882 Mbps PHY link carried 600
// clean), so the default is raised to 1000; override with --mbps to probe higher still.
var mbps = ladder ? 1000.0 : DefaultMbps;
var payload = DefaultPayload;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--ladder": break; // boolean flag, already read above
        case "--send": target = args[++i]; break;
        case "--port": port = int.Parse(args[++i]); break;
        case "--seconds": seconds = int.Parse(args[++i]); break;
        case "--mbps": mbps = double.Parse(args[++i]); break;
        case "--size": payload = int.Parse(args[++i]); break;
        default: Console.Error.WriteLine($"unknown option {args[i]}"); return 2;
    }
}

if (target is null)
{
    Console.Error.WriteLine("--send <ip> is required");
    return 2;
}
if (payload is < 8 or > 2048)
{
    Console.Error.WriteLine("--size must be between 8 and 2048 (the receiver's buffer is 2048)");
    return 2;
}

if (!IPAddress.TryParse(target, out var address))
{
    Console.Error.WriteLine($"'{target}' is not an IP address");
    return 2;
}

using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
udp.SendBufferSize = 4 << 20;
var endpoint = new IPEndPoint(address, port);

// Connect selects the outbound route without sending anything, so the local endpoint
// reveals which interface the packets leave from. A wrong source network is the most
// common reason the headset receives nothing.
udp.Connect(endpoint);
var source = udp.LocalEndPoint as IPEndPoint;

var datagram = new byte[payload];
uint sequence = 0;
// Offered rate in Mbps x10, stamped at offset 4 so the headset can log offered vs
// achieved without the operator remembering --mbps. The receiver only reads the
// sequence at offset 0, so this is backward compatible.
uint offeredX10 = (uint)Math.Round(mbps * 10);
var packetsPerSecond = mbps * 1e6 / 8.0 / payload;
var intervalMs = 1000.0 / packetsPerSecond;

Console.WriteLine(ladder
    ? $"ladder flood to {endpoint} for {seconds} s, cap {mbps:0.#} Mbps ({packetsPerSecond:0} packets/s, {payload} B each)"
    : $"sending to {endpoint} for {seconds} s at {mbps:0.#} Mbps ({packetsPerSecond:0} packets/s, {payload} B each)");
if (source is not null)
    Console.WriteLine($"  from local {source.Address} — confirm the headset is on this same network");
Console.WriteLine(ladder
    ? "press 'Auto Wi-Fi ladder' on the headset — it finds the ceiling itself"
    : "press 'Measure Wi-Fi' on the headset first if it is not already listening");

var clock = Stopwatch.StartNew();
var nextSend = 0.0;
long sent = 0;

while (clock.Elapsed.TotalSeconds < seconds)
{
    var now = clock.Elapsed.TotalMilliseconds;
    if (now < nextSend)
    {
        // Sleep for the coarse part of the wait, spin for the tail: Thread.Sleep's timer
        // resolution alone would halve the rate at 1400 B / 40 Mbps pacing.
        if (nextSend - now > 2) Thread.Sleep(1);
        else Thread.SpinWait(32);
        continue;
    }

    BinaryPrimitives.WriteUInt32LittleEndian(datagram, sequence);
    BinaryPrimitives.WriteUInt32LittleEndian(datagram.AsSpan(4), offeredX10);
    udp.SendTo(datagram, endpoint);
    sequence++;
    sent++;
    nextSend += intervalMs;

    // After a stall (debugger, hiccup) do not burst thousands of catch-up packets;
    // the receiver would read the burst as congestion rather than the steady rate.
    if (now - nextSend > 100) nextSend = now;
}

var elapsed = clock.Elapsed.TotalSeconds;
Console.WriteLine($"sent {sent} datagrams in {elapsed:0.0} s ({sent * payload * 8.0 / elapsed / 1e6:0.#} Mbps achieved)");
Console.WriteLine("read the results on the headset screen");
return 0;
