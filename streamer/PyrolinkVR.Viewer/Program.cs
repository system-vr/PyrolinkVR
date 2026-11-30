using System.Net;
using PyrolinkVR.Codec;
using PyrolinkVR.Encode;

// PyrolinkVR bring-up viewer: makes the streamer testable without a headset.
//
//   pyrolinkvr-viewer                 connect to 127.0.0.1:40221 and show frames
//   pyrolinkvr-viewer --host <ip>     connect to a streamer elsewhere on the LAN
//   pyrolinkvr-viewer --port <n>      non-default streamer port
//
// The streamer must be running with --host. This is not the VR client: it decodes to a
// window instead of presenting to a headset, but it receives and decodes the real wire
// format, so the server side is genuinely exercised.
//
// Exit codes: 0 ok (window closed), 2 native codec missing.

if (!CodecDevice.TryUseBuildTreeOutput())
{
    Console.Error.WriteLine(CodecDevice.MissingLibraryMessage);
    return 2;
}

var host = IPAddress.Loopback;
var port = BringUpHandshake.DefaultPort;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--host" when i + 1 < args.Length:
            if (!IPAddress.TryParse(args[++i], out var parsed))
            {
                Console.Error.WriteLine($"--host expects an IP address, got '{args[i]}'");
                return 1;
            }
            host = parsed;
            break;
        case "--port" when i + 1 < args.Length:
            port = int.Parse(args[++i]);
            break;
        case "--help":
            Console.WriteLine("pyrolinkvr-viewer [--host <ip>] [--port <n>]");
            Console.WriteLine($"  defaults: 127.0.0.1 port {BringUpHandshake.DefaultPort}");
            Console.WriteLine("  the streamer must be running with --host");
            return 0;
        default:
            Console.Error.WriteLine($"Unknown argument: {args[i]} (try --help)");
            return 1;
    }
}

var endpoint = new IPEndPoint(host, port);
using var handshake = BringUpHandshakeClient.Create();

ApplicationConfiguration.Initialize();
Application.Run(new PyrolinkVR.Viewer.ViewerWindow(handshake, endpoint));
return 0;