using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Org.BouncyCastle.Math.EC.Rfc8032;
using PyrolinkVR.Protocol;
using PyrolinkVR.Transport;

namespace PyrolinkVR.Encode;

/// <summary>
/// Headset display optics attached to an extended <see cref="BringUpHandshake.RoleClientHello"/>.
/// </summary>
public readonly record struct ClientOpticsHint(
    float[] FovLeft,
    float[] FovRight,
    float[] RelRotLeft,
    float[] RelRotRight,
    float IpdMeters,
    float RefreshHz);

/// <summary>
/// Headset identity and OpenXR interaction profile attached to <see cref="BringUpHandshake.RoleClientHello"/>.
/// </summary>
public readonly record struct ClientDeviceHint(
    ControllerFamily Family,
    bool PreferStageSpace,
    string Manufacturer,
    string Model,
    string Device,
    string RuntimeName,
    string InteractionProfile,
    bool SupportsSkipFrames = false,
    bool SupportsYCoCg = false,
    int MaxImageRectWidth = 0,
    int MaxImageRectHeight = 0,
    bool SupportsHostVersion = false,
    bool SupportsLogQuantCompact1 = false,
    bool SupportsWiredEthernet = false,
    bool SupportsHeaderYCoCg = false,
    bool SupportsHybridHevc = false,
    bool SupportsHybridFocusYCoCg = false,
    bool SupportsHybridSkipFrames = false);

/// <summary>
/// A deliberately minimal key exchange so the streamer and viewer can find each other
/// without any manually copied key material.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is not the production pairing flow and it is not authenticated.</b> It is an
/// unauthenticated X25519 exchange: a man in the middle on the same LAN could substitute
/// both public keys. That is acceptable for bring-up testing on a trusted network and is
/// exactly what the real flow (discovery → user approval → authenticated handshake)
/// replaces. It is called out here, and in the docs, so it cannot be mistaken for
/// finished security work.
/// </para>
/// <para>
/// The transport trick worth keeping: the client's video arrives on the <em>source port of
/// its handshake datagram</em>. That removes port negotiation entirely — the client picks
/// an ephemeral port, and the streamer replies and streams to it. No configured ports, no
/// second socket on the client.
/// </para>
/// </remarks>
public static class BringUpHandshake
{
    /// <summary>Handshake magic; distinct from discovery's 0xA6 and a datagram's 0xA7.</summary>
    public const byte Magic = 0xB7;

    public const byte Version = 1;

    /// <summary>Default UDP port the streamer listens on for handshakes.</summary>
    public const int DefaultPort = 40221;

    /// <summary>
    /// Magic + version + role + 32-byte public key + canvas width and height + layout.
    /// </summary>
    /// <remarks>
    /// The layout byte was added for stereo. It is explicit rather than inferred from the
    /// canvas aspect: a 3840x1920 desktop is also 2:1, and guessing would show a mirrored
    /// desktop as two bogus eyes.
    /// </remarks>
    public const int Size = 1 + 1 + 1 + SessionCrypto.KeySize + 4 + 4 + 1;

    /// <summary>Extra bytes appended for <see cref="LayoutFoveated"/>: focusX%, focusY%, periph%, focusMult%, chroma444.</summary>
    public const int FoveatedStreamingExtraSize = 5;

    /// <summary>UDP payload size of a full 1500 B Ethernet MTU probe (1472 + 20 IPv4 + 8 UDP = 1500).</summary>
    public const int FullMtuProbeUdpPayloadSize = 1472;

    /// <summary>Minimum padded ClientHello UDP payload that proves 1436 B video datagrams fit without fragmentation.</summary>
    public const int MinMaxPayloadProbeUdpSize = 1436;

    /// <summary>Magic marker (<c>'OPT1'</c> LE) and size for optional headset optics trailing <see cref="RoleClientHello"/>.</summary>
    public const int ClientOpticsMagic = 0x3154504F;
    public const int ClientOpticsExtraSize = 76;

    /// <summary>Magic marker (<c>'DEV1'</c> LE) and size for optional headset device profile trailing <see cref="RoleClientHello"/>.</summary>
    public const int ClientDeviceMagic = 0x31564544;
    public const int ClientDeviceExtraSize = 216;
    /// <summary>Bit 0 of <c>DEV1</c> reserved capability byte (+6): client honors foveated skip-view headers.</summary>
    public const byte ClientCapSkipFrames = 0x01;
    /// <summary>Bit 1 of <c>DEV1</c> reserved capability byte (+6): client supports headset-side Motion Reprojection (REPR).</summary>
    public const byte ClientCapMotionReprojection = 0x02;
    /// <summary>Magic marker (<c>'MAX1'</c> LE) and size for optional OpenXR maxImageRect trailer.</summary>
    public const int ClientMaxRectMagic = 0x3158414D;
    public const int ClientMaxRectExtraSize = 12;
    /// <summary>Bit 2 of <c>DEV1</c> reserved capability byte (+6): client supports full-range YCoCg video color space.</summary>
    public const byte ClientCapYCoCg = 0x04;
    /// <summary>Bit 3 of <c>DEV1</c> reserved capability byte (+6): client supports optional <c>'VER1'</c> trailer on <see cref="RoleHostReply"/>.</summary>
    public const byte ClientCapHostVersion = 0x08;
    /// <summary>Bit 4 of <c>DEV1</c> reserved capability byte (+6): client parses per-frame YCoCg color-space bits in <c>FoveatedViewHeader.coded_width</c>.</summary>
    public const byte ClientCapHeaderYCoCg = 0x10;
    /// <summary>Bit 5 of <c>DEV1</c> reserved capability byte (+6): client supports fast 128-way PyroWave LogQuant + Compact1 parallel packing.</summary>
    public const byte ClientCapLogQuantCompact1 = 0x20;
    /// <summary>Bit 6 of <c>DEV1</c> reserved capability byte (+6): client is connected over a wired Ethernet adapter.</summary>
    public const byte ClientCapWiredEthernet = 0x40;
    /// <summary>Client DEV1 capability bit 7: client supports Hybrid HEVC + PyroWave decode (Android MediaCodec or Linux V4L2 DMA-BUF).</summary>
    public const byte ClientCapHybridHevc = 0x80;
    /// <summary>Bit 0 of <c>DEV1</c> capability byte 2 (+7): client supports independent YCoCg-R color space on Hybrid PyroWave Focus views (Views 2 &amp; 3) while View 0 stays BT.709.</summary>
    public const byte ClientCap2HybridFocusYCoCg = 0x01;
    /// <summary>Bit 1 of <c>DEV1</c> capability byte 2 (+7): client supports 3-view Tier-1 duplicate skip frames in Hybrid mode (Views 0, 2, 3).</summary>
    public const byte ClientCap2HybridSkipFrames = 0x02;
    /// <summary>Magic marker (<c>'VER1'</c> LE) for optional streamer version trailer on <see cref="RoleHostReply"/>: 4B magic + 1B len + UTF-8.</summary>
    public const int HostVersionMagic = 0x31524556;
    /// <summary>Maximum UTF-8 byte length of the streamer version string in a <c>'VER1'</c> trailer.</summary>
    public const int MaxHostVersionBytes = 32;
    /// <summary>Magic marker (<c>'COD1'</c> LE) for optional video codec trailer on <see cref="RoleHostReply"/>: 4B magic + 1B VideoCodecId.</summary>
    public const int HostCodecMagic = 0x31444F43;
    /// <summary>Byte length of the optional <c>'COD1'</c> host codec trailer.</summary>
    public const int HostCodecTrailerSize = 5;
    /// <summary>Bit 1 of <see cref="RoleHostReply"/> extra flags byte: host encodes video planes with LogQuant + Compact1 parallel packing.</summary>
    public const byte HostFlagLogQuantCompact1 = 0x02;
    /// <summary>Bit 7 of <see cref="RoleHostReply"/> extra flags byte: host encodes video planes in full-range YCoCg.</summary>
    public const byte HostFlagYCoCg = 0x80;

    public const byte RoleClientHello = 1;
    public const byte RoleHostReply = 2;
    /// <summary>Sent by the host while an unapproved headset is awaiting user pairing confirmation on the PC.</summary>
    public const byte RolePairingPending = 3;

    /// <summary>One image for both eyes (desktop mirror).</summary>
    public const byte LayoutMono = 0;

    /// <summary>Left eye in the left half, right eye in the right half.</summary>
    public const byte LayoutSideBySide = 1;

    /// <summary>Four coded views per frame: peripheral left/right + focus left/right.</summary>
    public const byte LayoutFoveated = 2;

    /// <summary>
    /// Returns the clean streamer version string from assembly metadata (populated from the repo
    /// <c>VERSION</c> file via <c>Directory.Build.props</c>), with any <c>+build</c> metadata stripped.
    /// </summary>
    public static string GetStreamerVersionString()
    {
        var asm = typeof(BringUpHandshake).Assembly;
        var info = System.Reflection.CustomAttributeExtensions
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(asm)
            ?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plusIdx = info.IndexOf('+');
            return (plusIdx > 0 ? info[..plusIdx] : info).Trim();
        }
        return asm.GetName().Version?.ToString(3) ?? "";
    }

    /// <summary>
    /// Encodes a <c>'VER1'</c> host version trailer (4B magic + 1B length + UTF-8 bytes) into
    /// <paramref name="destination"/>. Returns the number of bytes written (0 if version is empty).
    /// </summary>
    public static int WriteHostVersionTrailer(Span<byte> destination, string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return 0;
        var utf8 = System.Text.Encoding.UTF8.GetBytes(version.Trim());
        var n = Math.Min(MaxHostVersionBytes, utf8.Length);
        if (n <= 0 || destination.Length < 5 + n) return 0;
        BinaryPrimitives.WriteInt32LittleEndian(destination, HostVersionMagic);
        destination[4] = (byte)n;
        utf8.AsSpan(0, n).CopyTo(destination.Slice(5, n));
        return 5 + n;
    }

    /// <summary>
    /// Encodes a <c>'COD1'</c> host video-codec trailer (4B magic + 1B codec id) into
    /// <paramref name="destination"/>. Returns 5 if written, or 0 for default PyroWave (0).
    /// </summary>
    public static int WriteHostCodecTrailer(Span<byte> destination, byte videoCodecId)
    {
        if (videoCodecId == 0 || destination.Length < HostCodecTrailerSize) return 0;
        BinaryPrimitives.WriteInt32LittleEndian(destination, HostCodecMagic);
        destination[4] = videoCodecId;
        return HostCodecTrailerSize;
    }

    /// <summary>
    /// Extracts the optional <c>'COD1'</c> video codec id from a <see cref="RoleHostReply"/>
    /// datagram, or returns 0 (PyroWave) if absent.
    /// </summary>
    public static byte TryReadHostCodecTrailer(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length < Size + HostCodecTrailerSize || datagram[0] != Magic || datagram[1] != Version || datagram[2] != RoleHostReply)
            return 0;
        var offset = datagram.Length - HostCodecTrailerSize;
        return BinaryPrimitives.ReadInt32LittleEndian(datagram.Slice(offset, 4)) == HostCodecMagic
            ? datagram[offset + 4]
            : (byte)0;
    }

    /// <summary>
    /// Clamps a client-reported OpenXR refresh rate to a sane VR range (59–145 Hz),
    /// falling back to the requested refresh rate or <paramref name="defaultHz"/> when
    /// a runtime (such as Valve Lepton) reports 0 or an out-of-range value like 24 Hz.
    /// </summary>
    public static float SanitizeRefreshRateHz(float reportedHz, int requestedHz, float defaultHz = 72f)
    {
        if (float.IsFinite(reportedHz) && reportedHz >= 59f && reportedHz <= 145f)
            return reportedHz;
        if (requestedHz >= 60 && requestedHz <= 144)
            return requestedHz;
        return defaultHz;
    }

    /// <summary>Writes one handshake datagram into <paramref name="destination"/>.</summary>
        /// <remarks>
        /// The reply carries the streamer's canvas extent. Without it the viewer has to guess,
        /// and a guess that disagrees with the streamer creates a decoder at the wrong extent —
        /// which fails to decode and looks exactly like a transport fault.
        /// </remarks>
        public static void Write(Span<byte> destination, byte role, ReadOnlySpan<byte> publicKey,
            int width = 0, int height = 0, byte layout = LayoutMono,
            byte focusXPct = 35, byte focusYPct = 35, byte periphPct = 30, byte focusMultPct = 100,
            bool chroma444 = false,
            bool compositorFilter = true, bool clientLumaSharpen = true,
            bool smoothJitterBuffer = true,
            bool ycocg = false,
            bool logQuantCompact1 = false)
        {
            byte extraFlags = (byte)(
                (chroma444 ? 0x01 : 0) |
                (logQuantCompact1 ? HostFlagLogQuantCompact1 : 0) |
                (compositorFilter ? 0x04 : 0) |
                (clientLumaSharpen ? 0x08 : 0) |
                0x10 |
                (smoothJitterBuffer ? 0x20 : 0) |
                0x40 |
                (ycocg ? HostFlagYCoCg : 0));
            var need = layout == LayoutFoveated && destination.Length >= Size + FoveatedStreamingExtraSize
                ? Size + FoveatedStreamingExtraSize
                : (destination.Length >= Size + 1 ? Size + 1 : Size);
            if (destination.Length < need)
                throw new ArgumentException($"need {need} bytes, got {destination.Length}", nameof(destination));
            if (publicKey.Length != SessionCrypto.KeySize)
                throw new ArgumentException("public key must be 32 bytes", nameof(publicKey));

            destination[0] = Magic;
            destination[1] = Version;
            destination[2] = role;
            publicKey.CopyTo(destination[3..]);
            BinaryPrimitives.WriteInt32LittleEndian(destination[(3 + SessionCrypto.KeySize)..], width);
            BinaryPrimitives.WriteInt32LittleEndian(destination[(3 + SessionCrypto.KeySize + 4)..], height);
            destination[3 + SessionCrypto.KeySize + 8] = layout;
            if (layout == LayoutFoveated && destination.Length >= Size + FoveatedStreamingExtraSize)
            {
                destination[Size] = focusXPct;
                destination[Size + 1] = focusYPct;
                destination[Size + 2] = periphPct;
                destination[Size + 3] = focusMultPct;
                destination[Size + 4] = extraFlags;
            }
            else if (destination.Length >= Size + 1)
            {
                destination[Size] = extraFlags;
            }
        }

        /// <summary>Writes a <see cref="RoleClientHello"/> datagram with live headset optics appended.</summary>
        public static void WriteClientHelloWithOptics(Span<byte> destination, ReadOnlySpan<byte> publicKey,
            int reqRefreshHz, int reqHeight, in ClientOpticsHint optics)
        {
            if (destination.Length < Size + ClientOpticsExtraSize)
                throw new ArgumentException($"need {Size + ClientOpticsExtraSize} bytes, got {destination.Length}", nameof(destination));
            if (optics.FovLeft.Length != 4 || optics.FovRight.Length != 4 ||
                optics.RelRotLeft.Length != 4 || optics.RelRotRight.Length != 4)
                throw new ArgumentException("optics arrays must have length 4", nameof(optics));

            Write(destination, RoleClientHello, publicKey, reqRefreshHz, reqHeight, LayoutMono);
            var ext = destination[Size..];
            BinaryPrimitives.WriteInt32LittleEndian(ext, ClientOpticsMagic);
            int offset = 4;
            for (int i = 0; i < 4; i++) { BinaryPrimitives.WriteSingleLittleEndian(ext[offset..], optics.FovLeft[i]); offset += 4; }
            for (int i = 0; i < 4; i++) { BinaryPrimitives.WriteSingleLittleEndian(ext[offset..], optics.FovRight[i]); offset += 4; }
            for (int i = 0; i < 4; i++) { BinaryPrimitives.WriteSingleLittleEndian(ext[offset..], optics.RelRotLeft[i]); offset += 4; }
            for (int i = 0; i < 4; i++) { BinaryPrimitives.WriteSingleLittleEndian(ext[offset..], optics.RelRotRight[i]); offset += 4; }
            BinaryPrimitives.WriteSingleLittleEndian(ext[offset..], optics.IpdMeters); offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(ext[offset..], optics.RefreshHz);
        }

        /// <summary>Writes a <see cref="RoleClientHello"/> datagram with live headset optics and device profile appended.</summary>
        public static void WriteClientHelloWithOpticsAndDevice(Span<byte> destination, ReadOnlySpan<byte> publicKey,
            int reqRefreshHz, int reqHeight, in ClientOpticsHint optics, in ClientDeviceHint device)
        {
            if (destination.Length < Size + ClientOpticsExtraSize + ClientDeviceExtraSize)
                throw new ArgumentException($"need {Size + ClientOpticsExtraSize + ClientDeviceExtraSize} bytes, got {destination.Length}", nameof(destination));
            WriteClientHelloWithOptics(destination, publicKey, reqRefreshHz, reqHeight, optics);
            WriteDeviceBlock(destination[(Size + ClientOpticsExtraSize)..], device);
        }

        private static void WriteDeviceBlock(Span<byte> dst, in ClientDeviceHint device)
        {
            BinaryPrimitives.WriteInt32LittleEndian(dst, ClientDeviceMagic);
            dst[4] = (byte)device.Family;
            dst[5] = device.PreferStageSpace ? (byte)1 : (byte)0;
            dst[6] = 0;
            dst[7] = 0;
            WriteUtf8Fixed(dst.Slice(8, 32), device.Manufacturer);
            WriteUtf8Fixed(dst.Slice(40, 48), device.Model);
            WriteUtf8Fixed(dst.Slice(88, 32), device.Device);
            WriteUtf8Fixed(dst.Slice(120, 48), device.RuntimeName);
            WriteUtf8Fixed(dst.Slice(168, 48), device.InteractionProfile);
        }

        /// <summary>
        /// Extracts the optional <c>'VER1'</c> streamer version trailer from a <see cref="RoleHostReply"/>
        /// datagram, or returns <see langword="null"/> if absent.
        /// </summary>
        public static string? TryReadHostVersionTrailer(ReadOnlySpan<byte> datagram)
        {
            if (datagram.Length < Size + 5 || datagram[0] != Magic || datagram[1] != Version || datagram[2] != RoleHostReply)
                return null;
            var span = datagram;
            if (span.Length >= Size + HostCodecTrailerSize &&
                BinaryPrimitives.ReadInt32LittleEndian(span.Slice(span.Length - HostCodecTrailerSize, 4)) == HostCodecMagic)
            {
                span = span[..^HostCodecTrailerSize];
            }
            foreach (var baseLen in new[] { Size + FoveatedStreamingExtraSize, Size + 4, Size + 1, Size })
            {
                if (span.Length >= baseLen + 5 &&
                    BinaryPrimitives.ReadInt32LittleEndian(span.Slice(baseLen, 4)) == HostVersionMagic)
                {
                    var vlen = span[baseLen + 4];
                    if (vlen > 0 && vlen <= MaxHostVersionBytes && span.Length == baseLen + 5 + vlen)
                    {
                        return System.Text.Encoding.UTF8.GetString(datagram.Slice(baseLen + 5, vlen));
                    }
                }
            }
            return null;
        }

        private static void WriteUtf8Fixed(Span<byte> dst, string? value)
        {
            dst.Clear();
            if (string.IsNullOrEmpty(value)) return;
            var utf8 = System.Text.Encoding.UTF8.GetBytes(value);
            var n = Math.Min(dst.Length - 1, utf8.Length);
            utf8.AsSpan(0, n).CopyTo(dst);
        }

        private static string ReadUtf8Fixed(ReadOnlySpan<byte> src)
        {
            var nul = src.IndexOf((byte)0);
            var slice = nul >= 0 ? src[..nul] : src;
            return System.Text.Encoding.UTF8.GetString(slice);
        }

        /// <summary>
        /// Parses a handshake datagram. Returns false for anything malformed, rather than
        /// throwing: this reads attacker-controlled input.
        /// </summary>
        public static bool TryRead(
            ReadOnlySpan<byte> datagram, out byte role, out byte[] publicKey, out int width, out int height,
            out byte layout) =>
            TryRead(datagram, out role, out publicKey, out width, out height, out layout, out _, out _, out _, out _, out _, out _);

        public static bool TryRead(
            ReadOnlySpan<byte> datagram, out byte role, out byte[] publicKey, out int width, out int height,
            out byte layout, out byte focusXPct, out byte focusYPct, out byte periphPct, out byte focusMultPct) =>
            TryRead(datagram, out role, out publicKey, out width, out height, out layout,
                out focusXPct, out focusYPct, out periphPct, out focusMultPct, out _, out _);

        /// <summary>
        /// Parses a handshake datagram including optional foveated streaming split percentages and chroma flag.
        /// </summary>
        public static bool TryRead(
            ReadOnlySpan<byte> datagram, out byte role, out byte[] publicKey, out int width, out int height,
            out byte layout, out byte focusXPct, out byte focusYPct, out byte periphPct, out byte focusMultPct,
            out bool chroma444) =>
            TryRead(datagram, out role, out publicKey, out width, out height, out layout,
                out focusXPct, out focusYPct, out periphPct, out focusMultPct, out chroma444, out _);

        /// <summary>
        /// Parses a handshake datagram including optional foveated streaming splits, chroma flag, and client headset optics.
        /// </summary>
        public static bool TryRead(
            ReadOnlySpan<byte> datagram, out byte role, out byte[] publicKey, out int width, out int height,
            out byte layout, out byte focusXPct, out byte focusYPct, out byte periphPct, out byte focusMultPct,
            out bool chroma444, out ClientOpticsHint? clientOptics) =>
            TryRead(datagram, out role, out publicKey, out width, out height, out layout,
                out focusXPct, out focusYPct, out periphPct, out focusMultPct, out chroma444, out clientOptics, out _);

        /// <summary>
        /// Parses a handshake datagram including optional foveated streaming splits, chroma flag, client optics, and device profile.
        /// </summary>
        public readonly record struct ClientIdentity(
            string DeviceIdBase64,
            byte[] Ed25519PublicKey,
            string FingerprintHex);

        public const int Idn1TrailerSize = 4 + 32 + 64;
        private static ReadOnlySpan<byte> Idn1Magic => "IDN1"u8;
        private static ReadOnlySpan<byte> Idn1Domain => "pyrolinkvr-idn1-v1"u8;

        private static bool TryParseAndVerifyIdn1(
            ReadOnlySpan<byte> trailer,
            ReadOnlySpan<byte> clientEphemeralX25519PubKey,
            out ClientIdentity identity)
        {
            identity = default;
            if (trailer.Length < Idn1TrailerSize || !trailer[..4].SequenceEqual(Idn1Magic))
                return false;

            var pubKey = trailer.Slice(4, 32).ToArray();
            var signature = trailer.Slice(36, 64).ToArray();

            var message = new byte[Idn1Domain.Length + 32];
            Idn1Domain.CopyTo(message);
            clientEphemeralX25519PubKey.CopyTo(message.AsSpan(Idn1Domain.Length));

            if (!Ed25519.Verify(signature, 0, pubKey, 0, message, 0, message.Length))
                return false;

            var deviceId = PairingStore.ComputeDeviceId(pubKey);
            var fingerprint = Convert.ToHexString(SHA256.HashData(pubKey))[..8];
            identity = new ClientIdentity(deviceId, pubKey, fingerprint);
            return true;
        }

        public static bool TryRead(
            ReadOnlySpan<byte> datagram, out byte role, out byte[] publicKey, out int width, out int height,
            out byte layout, out byte focusXPct, out byte focusYPct, out byte periphPct, out byte focusMultPct,
            out bool chroma444, out ClientOpticsHint? clientOptics, out ClientDeviceHint? clientDevice) =>
            TryRead(datagram, out role, out publicKey, out width, out height, out layout, out focusXPct, out focusYPct,
                out periphPct, out focusMultPct, out chroma444, out clientOptics, out clientDevice, out _);

        public static bool TryRead(
            ReadOnlySpan<byte> datagram, out byte role, out byte[] publicKey, out int width, out int height,
            out byte layout, out byte focusXPct, out byte focusYPct, out byte periphPct, out byte focusMultPct,
            out bool chroma444, out ClientOpticsHint? clientOptics, out ClientDeviceHint? clientDevice,
            out ClientIdentity? clientIdentity)
        {
            role = 0;
            publicKey = [];
            width = 0;
            height = 0;
            layout = LayoutMono;
            focusXPct = 35;
            focusYPct = 35;
            periphPct = 30;
            focusMultPct = 100;
            chroma444 = false;
            clientOptics = null;
            clientDevice = null;
            clientIdentity = null;
            if (datagram.Length < Size || datagram.Length > FullMtuProbeUdpPayloadSize) return false;
            if (datagram[0] != Magic || datagram[1] != Version) return false;

            role = datagram[2];
            if (role != RoleClientHello && role != RoleHostReply && role != RolePairingPending) return false;

            var isPaddedMtuProbe = role == RoleClientHello &&
                                   datagram.Length >= MinMaxPayloadProbeUdpSize &&
                                   datagram.Length <= FullMtuProbeUdpPayloadSize;
            if (!isPaddedMtuProbe)
            {
                var unpaddedLen = datagram.Length;
                if (role == RoleHostReply)
                {
                    // Strip optional 'COD1' trailer (4B magic + 1B codecId) before checking 'VER1'.
                    if (unpaddedLen >= Size + HostCodecTrailerSize &&
                        BinaryPrimitives.ReadInt32LittleEndian(datagram.Slice(unpaddedLen - HostCodecTrailerSize, 4)) == HostCodecMagic)
                    {
                        unpaddedLen -= HostCodecTrailerSize;
                    }
                    // Strip optional 'VER1' trailer (4B magic + 1B len + UTF-8) if present after base reply.
                    foreach (var baseLen in new[] { Size + FoveatedStreamingExtraSize, Size + 4, Size + 1, Size })
                    {
                        if (unpaddedLen >= baseLen + 5 &&
                            BinaryPrimitives.ReadInt32LittleEndian(datagram.Slice(baseLen, 4)) == HostVersionMagic)
                        {
                            var vlen = datagram[baseLen + 4];
                            if (vlen <= MaxHostVersionBytes && unpaddedLen == baseLen + 5 + vlen)
                            {
                                unpaddedLen = baseLen;
                                break;
                            }
                        }
                    }
                }
                if (role == RoleClientHello &&
                    unpaddedLen >= Size + ClientMaxRectExtraSize &&
                    BinaryPrimitives.ReadInt32LittleEndian(datagram.Slice(unpaddedLen - ClientMaxRectExtraSize, 4)) == ClientMaxRectMagic)
                {
                    unpaddedLen -= ClientMaxRectExtraSize;
                }
                if (unpaddedLen != Size && unpaddedLen != Size + 1 &&
                    unpaddedLen != Size + 4 && unpaddedLen != Size + FoveatedStreamingExtraSize &&
                    unpaddedLen != Size + ClientOpticsExtraSize &&
                    unpaddedLen != Size + ClientDeviceExtraSize &&
                    unpaddedLen != Size + ClientOpticsExtraSize + ClientDeviceExtraSize &&
                    unpaddedLen != Size + Idn1TrailerSize &&
                    unpaddedLen != Size + ClientOpticsExtraSize + Idn1TrailerSize &&
                    unpaddedLen != Size + ClientDeviceExtraSize + Idn1TrailerSize &&
                    unpaddedLen != Size + ClientOpticsExtraSize + ClientDeviceExtraSize + Idn1TrailerSize)
                    return false;
            }

            publicKey = datagram.Slice(3, SessionCrypto.KeySize).ToArray();
            width = BinaryPrimitives.ReadInt32LittleEndian(datagram[(3 + SessionCrypto.KeySize)..]);
            height = BinaryPrimitives.ReadInt32LittleEndian(datagram[(3 + SessionCrypto.KeySize + 4)..]);
            layout = datagram[3 + SessionCrypto.KeySize + 8];
            var effectiveLen = datagram.Length;
            if (role == RoleHostReply)
            {
                if (effectiveLen >= Size + HostCodecTrailerSize &&
                    BinaryPrimitives.ReadInt32LittleEndian(datagram.Slice(effectiveLen - HostCodecTrailerSize, 4)) == HostCodecMagic)
                {
                    effectiveLen -= HostCodecTrailerSize;
                }
                foreach (var baseLen in new[] { Size + FoveatedStreamingExtraSize, Size + 4, Size + 1, Size })
                {
                    if (effectiveLen >= baseLen + 5 &&
                        BinaryPrimitives.ReadInt32LittleEndian(datagram.Slice(baseLen, 4)) == HostVersionMagic)
                    {
                        var vlen = datagram[baseLen + 4];
                        if (vlen <= MaxHostVersionBytes && effectiveLen == baseLen + 5 + vlen)
                        {
                            effectiveLen = baseLen;
                            break;
                        }
                    }
                }
            }
            if (effectiveLen == Size + 1)
            {
                chroma444 = (datagram[Size] & 0x01) != 0;
            }
            else if (effectiveLen == Size + 4 || effectiveLen == Size + FoveatedStreamingExtraSize)
            {
                if (layout != LayoutFoveated) return false;
                focusXPct = datagram[Size];
                focusYPct = datagram[Size + 1];
                periphPct = datagram[Size + 2];
                focusMultPct = datagram[Size + 3];
                if (effectiveLen == Size + FoveatedStreamingExtraSize)
                    chroma444 = (datagram[Size + 4] & 0x01) != 0;
            }
            else if (effectiveLen > Size)
            {
                if (role != RoleClientHello) return false;
                int cursor = Size;
                if (cursor + ClientOpticsExtraSize <= datagram.Length &&
                    BinaryPrimitives.ReadInt32LittleEndian(datagram.Slice(cursor, 4)) == ClientOpticsMagic)
                {
                    var ext = datagram.Slice(cursor, ClientOpticsExtraSize);
                    cursor += ClientOpticsExtraSize;
                    var fov0 = new float[4];
                    var fov1 = new float[4];
                    var rl = new float[4];
                    var rr = new float[4];
                    int off = 4;
                    for (int i = 0; i < 4; i++) { fov0[i] = BinaryPrimitives.ReadSingleLittleEndian(ext[off..]); off += 4; }
                    for (int i = 0; i < 4; i++) { fov1[i] = BinaryPrimitives.ReadSingleLittleEndian(ext[off..]); off += 4; }
                    for (int i = 0; i < 4; i++) { rl[i] = BinaryPrimitives.ReadSingleLittleEndian(ext[off..]); off += 4; }
                    for (int i = 0; i < 4; i++) { rr[i] = BinaryPrimitives.ReadSingleLittleEndian(ext[off..]); off += 4; }
                    var ipd = BinaryPrimitives.ReadSingleLittleEndian(ext[off..]); off += 4;
                    var hz = BinaryPrimitives.ReadSingleLittleEndian(ext[off..]);
                    for (int i = 0; i < 4; i++)
                    {
                        if (!float.IsFinite(fov0[i]) || !float.IsFinite(fov1[i]) ||
                            !float.IsFinite(rl[i]) || !float.IsFinite(rr[i]))
                            return false;
                    }
                    if (!float.IsFinite(ipd) || !float.IsFinite(hz)) return false;
                    if (fov0[1] <= fov0[0] || fov0[2] <= fov0[3] || MathF.Abs(fov0[1]) <= 0.01f) return false;
                    float n0 = rl[0] * rl[0] + rl[1] * rl[1] + rl[2] * rl[2] + rl[3] * rl[3];
                    float n1 = rr[0] * rr[0] + rr[1] * rr[1] + rr[2] * rr[2] + rr[3] * rr[3];
                    if (n0 < 0.25f || n1 < 0.25f) return false;
                    clientOptics = new ClientOpticsHint(fov0, fov1, rl, rr, ipd, hz);
                }
                if (cursor + ClientDeviceExtraSize <= datagram.Length &&
                    BinaryPrimitives.ReadInt32LittleEndian(datagram.Slice(cursor, 4)) == ClientDeviceMagic)
                {
                    var dev = datagram.Slice(cursor, ClientDeviceExtraSize);
                    cursor += ClientDeviceExtraSize;
                    var rawFamily = dev[4];
                    var family = Enum.IsDefined(typeof(ControllerFamily), rawFamily)
                        ? (ControllerFamily)rawFamily
                        : ControllerFamily.Generic;
                    clientDevice = new ClientDeviceHint(
                        family,
                        dev[5] != 0,
                        ReadUtf8Fixed(dev.Slice(8, 32)),
                        ReadUtf8Fixed(dev.Slice(40, 48)),
                        ReadUtf8Fixed(dev.Slice(88, 32)),
                        ReadUtf8Fixed(dev.Slice(120, 48)),
                        ReadUtf8Fixed(dev.Slice(168, 48)),
                        SupportsSkipFrames: (dev[6] & ClientCapSkipFrames) != 0,
                        SupportsYCoCg: (dev[6] & ClientCapYCoCg) != 0,
                        SupportsHostVersion: (dev[6] & ClientCapHostVersion) != 0,
                        SupportsLogQuantCompact1: (dev[6] & ClientCapLogQuantCompact1) != 0,
                        SupportsWiredEthernet: (dev[6] & ClientCapWiredEthernet) != 0,
                        SupportsHeaderYCoCg: (dev[6] & ClientCapHeaderYCoCg) != 0,
                        SupportsHybridHevc: (dev[6] & ClientCapHybridHevc) != 0,
                        SupportsHybridFocusYCoCg: (dev[7] & ClientCap2HybridFocusYCoCg) != 0,
                        SupportsHybridSkipFrames: (dev[7] & ClientCap2HybridSkipFrames) != 0);
                }
                if (cursor + Idn1TrailerSize <= datagram.Length &&
                    datagram.Slice(cursor, 4).SequenceEqual(Idn1Magic))
                {
                    if (!TryParseAndVerifyIdn1(datagram.Slice(cursor, Idn1TrailerSize), publicKey, out var verifiedId))
                        return false;
                    clientIdentity = verifiedId;
                    cursor += Idn1TrailerSize;
                }
                if (cursor + ClientMaxRectExtraSize <= datagram.Length &&
                    BinaryPrimitives.ReadInt32LittleEndian(datagram.Slice(cursor, 4)) == ClientMaxRectMagic)
                {
                    var maxW = (int)BinaryPrimitives.ReadUInt32LittleEndian(datagram.Slice(cursor + 4, 4));
                    var maxH = (int)BinaryPrimitives.ReadUInt32LittleEndian(datagram.Slice(cursor + 8, 4));
                    cursor += ClientMaxRectExtraSize;
                    if (maxW > 0 && maxH > 0 && maxW <= 16384 && maxH <= 16384)
                    {
                        clientDevice = clientDevice.HasValue
                            ? clientDevice.Value with { MaxImageRectWidth = maxW, MaxImageRectHeight = maxH }
                            : new ClientDeviceHint(
                                ControllerFamily.Generic, false, "", "", "", "", "",
                                MaxImageRectWidth: maxW, MaxImageRectHeight: maxH);
                    }
                }
                if (cursor < datagram.Length)
                {
                    if (!isPaddedMtuProbe) return false;
                    for (int i = cursor; i < datagram.Length; i++)
                    {
                        if (datagram[i] != 0) return false;
                    }
                }
            }
            // An unknown layout must not be silently treated as stereo or mono: either guess
            // renders something wrong. Refuse the session instead.
            return layout == LayoutMono || layout == LayoutSideBySide || layout == LayoutFoveated;
        }
}

/// <summary>
/// Streamer-side handshake: waits for one client, remembers where to send video.
/// </summary>
/// <remarks>
/// One client at a time, deliberately. The full pairing flow tracks approved devices by
/// identity and supports reconnection; a bring-up handshake attaches one viewer at a time.
/// </remarks>
public sealed class BringUpHandshakeHost : IDisposable
{
    private readonly UdpClient _socket;
        private readonly X25519KeyPair _ownKeys;
        private readonly int _canvasWidth;
        private readonly int _canvasHeight;
        private readonly byte _layout;
        private readonly byte _focusXPct;
        private readonly byte _focusYPct;
        private readonly byte _periphPct;
        private readonly byte _focusMultPct;
        private readonly bool _chroma444;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<IPAddress, long> _authorizedSpeedTestPeers = new();
        private readonly UdpSpeedTestHost _speedTestHost;
        private bool _disposed;

        /// <summary>
        /// How long a hello from an already-accepted (endpoint, key) pair is treated as a
        /// retransmit rather than a new client.
        /// </summary>
        /// <remarks>
        /// The viewer resends its hello every ~500 ms until it reads a reply. If the host thread
        /// is delayed past that interval, a retransmit is still queued when the host next polls,
        /// and without this window it would be reported as a brand-new client carrying the
        /// previous client's key — which the reconnect path would then treat as a fresh session.
        /// </remarks>
        private const long DuplicateHelloWindowMs = 2_000;

        private IPEndPoint? _lastAcceptedClient;
        private byte[]? _lastAcceptedKey;
        private long _lastAcceptedAtMs;
        private readonly FramedTcpListener? _tcpListener;
        private readonly FramedTcpListener? _tcpControlListener;
        private FramedTcpDatagramChannel? _pendingTcpChannel;
        private FramedTcpDatagramChannel? _pendingTcpControlChannel;
        private readonly byte[] _tcpHandshakeBuf = new byte[4096];

        /// <summary>True when the most recent accepted ClientHello arrived over the loopback USB TCP tunnel.</summary>
        public bool LastHelloWasUsbTcp { get; private set; }

        /// <summary>
        /// Transfers ownership of the accepted USB TCP channel to <see cref="BringUpStreamer"/>.
        /// Returns null when the last handshake arrived over UDP.
        /// </summary>
        public FramedTcpDatagramChannel? TakeUsbTcpChannel()
        {
            var ch = _pendingTcpChannel;
            _pendingTcpChannel = null;
            LastHelloWasUsbTcp = false;
            return ch;
        }

        public FramedTcpDatagramChannel? TakeUsbControlTcpChannel(IPAddress? expectedPeerAddress = null)
        {
            // Poll once more in case the control TCP channel finished connecting right after ClientHello.
            if (_tcpControlListener is not null &&
                _tcpControlListener.TryAccept(out var acceptedCtrl, FramedTcpDatagramChannel.ControlSendBufferBytes) &&
                acceptedCtrl is not null)
            {
                if (IsPrivateOrLinkLocalLan(acceptedCtrl.RemoteEndPoint.Address))
                {
                    _pendingTcpControlChannel?.Dispose();
                    _pendingTcpControlChannel = acceptedCtrl;
                }
                else
                {
                    acceptedCtrl.Dispose();
                }
            }
            var ch = _pendingTcpControlChannel;
            if (ch is not null && expectedPeerAddress is not null)
            {
                var exp = expectedPeerAddress.IsIPv4MappedToIPv6 ? expectedPeerAddress.MapToIPv4() : expectedPeerAddress;
                var got = ch.RemoteEndPoint.Address.IsIPv4MappedToIPv6 ? ch.RemoteEndPoint.Address.MapToIPv4() : ch.RemoteEndPoint.Address;
                if (!exp.Equals(got))
                    return null;
            }
            _pendingTcpControlChannel = null;
            return ch;
        }

        private static FramedTcpListener? TryCreateTcpListener(int port)
        {
            if (port <= 0) return null;
            // Bind Any so both ADB loopback USB 3 and private-LAN USB Ethernet adapters can use
            // 48 KB Framed TCP super-frames; non-LAN peers are rejected immediately on accept.
            try { return new FramedTcpListener(port, IPAddress.Any); }
            catch
            {
                try { return new FramedTcpListener(port, IPAddress.Loopback); }
                catch { return null; }
            }
        }

        private BringUpHandshakeHost(UdpClient socket, int port, X25519KeyPair ownKeys, int canvasWidth, int canvasHeight,
            byte layout, byte focusXPct, byte focusYPct, byte periphPct, byte focusMultPct, bool chroma444)
        {
            _socket = socket;
            Port = port;
            _ownKeys = ownKeys;
            _canvasWidth = canvasWidth;
            _canvasHeight = canvasHeight;
            _layout = layout;
            _focusXPct = focusXPct;
            _focusYPct = focusYPct;
            _periphPct = periphPct;
            _focusMultPct = focusMultPct;
            _chroma444 = chroma444;
            _speedTestHost = new UdpSpeedTestHost(IsAuthorizedSpeedTestPeer);
            _tcpListener = TryCreateTcpListener(port);
            _tcpControlListener = TryCreateTcpListener(port + PyrolinkVR.Platform.AdbReverseManager.ControlPortOffset);
        }

        private bool IsAuthorizedSpeedTestPeer(IPAddress ip)
        {
            if (IPAddress.IsLoopback(ip)) return true;
            if (_externalSpeedTestAuth is not null && _externalSpeedTestAuth(ip)) return true;
            if (_authorizedSpeedTestPeers.TryGetValue(ip, out var atMs))
            {
                if (Environment.TickCount64 - atMs <= 300_000) return true;
                _authorizedSpeedTestPeers.TryRemove(ip, out _);
            }
            return false;
        }

        private Func<IPAddress, bool>? _externalSpeedTestAuth;
        private Action<IPAddress>? _onAcceptedHello;

        /// <summary>
        /// Configures session-spanning speed-test peer authorization and accepted-hello recording
        /// so paired headsets remain authorized across standby/reconnects and Wi-Fi/USB-Ethernet switches.
        /// </summary>
        public void SetSpeedTestAuthorization(Func<IPAddress, bool>? isAuthorizedPeer, Action<IPAddress>? onAcceptedHello)
        {
            _externalSpeedTestAuth = isAuthorizedPeer;
            _onAcceptedHello = onAcceptedHello;
        }

        public static bool IsPrivateOrLinkLocalLan(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();

            if (IPAddress.IsLoopback(address))
                return true;

            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = address.GetAddressBytes();
                return b[0] == 10
                    || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                    || (b[0] == 192 && b[1] == 168)
                    || (b[0] == 169 && b[1] == 254);
            }

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                return address.IsIPv6LinkLocal || (address.GetAddressBytes()[0] & 0xFE) == 0xFC;
            }

            return false;
        }

        private Action<string>? _log;
        private readonly Dictionary<(IPAddress Ip, uint UploadId), (long StartedTickMs, ushort Total, byte[]?[] Chunks)> _logUploads = new();

        /// <summary>Sets an optional log callback for standby LAN speed test runs and headset log uploads.</summary>
        public void SetSpeedTestLogger(Action<string>? log)
        {
            _log = log;
            _speedTestHost.SetLogger(log);
        }

        public bool TryHandleClientLogChunk(byte[] datagram, IPEndPoint remote, Action<string>? log = null,
            FramedTcpDatagramChannel? tcpReplyChannel = null)
        {
            if (datagram.Length < 12 ||
                datagram[0] != (byte)'P' || datagram[1] != (byte)'L' ||
                datagram[2] != (byte)'O' || datagram[3] != (byte)'G')
            {
                return false;
            }

            uint uploadId = BinaryPrimitives.ReadUInt32LittleEndian(datagram.AsSpan(4, 4));
            ushort idx = BinaryPrimitives.ReadUInt16LittleEndian(datagram.AsSpan(8, 2));
            ushort total = BinaryPrimitives.ReadUInt16LittleEndian(datagram.AsSpan(10, 2));
            if (total == 0 || total > 64 || idx >= total || datagram.Length > 1412)
                return true;

            long nowMs = Environment.TickCount64;
            if (_logUploads.Count > 0)
            {
                List<(IPAddress, uint)>? expired = null;
                foreach (var kvp in _logUploads)
                {
                    if (nowMs - kvp.Value.StartedTickMs > 10_000)
                        (expired ??= new List<(IPAddress, uint)>()).Add(kvp.Key);
                }
                if (expired is not null)
                {
                    foreach (var k in expired) _logUploads.Remove(k);
                }
            }

            var ip = remote.Address.IsIPv4MappedToIPv6 ? remote.Address.MapToIPv4() : remote.Address;
            var key = (ip, uploadId);
            if (!_logUploads.TryGetValue(key, out var state))
            {
                if (_logUploads.Count >= 4) return true;
                state = (nowMs, total, new byte[total][]);
                _logUploads[key] = state;
            }
            if (state.Total != total) return true;

            state.Chunks[idx] = datagram.AsSpan(12).ToArray();
            for (int i = 0; i < total; i++)
            {
                if (state.Chunks[i] is null) return true;
            }

            _logUploads.Remove(key);
            try
            {
                string logDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PyrolinkVR", "logs");
                Directory.CreateDirectory(logDir);
                string outPath = Path.Combine(logDir, $"client-upload-{DateTime.Now:yyyyMMdd-HHmmss}.log");
                using (var fs = File.Create(outPath))
                {
                    for (int i = 0; i < total; i++)
                    {
                        var chunk = state.Chunks[i]!;
                        fs.Write(chunk, 0, chunk.Length);
                    }
                }
                (log ?? _log)?.Invoke($"logs        received headset log from {ip} -> {outPath}");

                byte[] ack = new byte[8];
                ack[0] = (byte)'P'; ack[1] = (byte)'L'; ack[2] = (byte)'O'; ack[3] = (byte)'K';
                BinaryPrimitives.WriteUInt32LittleEndian(ack.AsSpan(4, 4), uploadId);
                try
                {
                    if (tcpReplyChannel is not null)
                        tcpReplyChannel.EnqueueSend(ack, isVideo: false);
                    else
                        _socket.Send(ack, ack.Length, remote);
                }
                catch { }
            }
            catch (Exception ex)
            {
                (log ?? _log)?.Invoke($"logs        failed to save headset log upload: {ex.Message}");
            }
            return true;
        }

        public int Port { get; }

        /// <summary>
        /// This streamer's keypair. Generated once at creation, so the key it advertises in the
        /// reply is the same key it later derives with — a mismatch here is silently fatal.
        /// </summary>
        public X25519KeyPair OwnKeys => _ownKeys;

        /// <summary>
        /// True when the most recently accepted <see cref="BringUpHandshake.RoleClientHello"/> arrived
        /// padded to a full 1500 B Ethernet MTU (1472 B UDP payload), confirming <see cref="DatagramHeader.MaxPayloadSize"/>
        /// (1436 B) fits without fragmentation.
        /// </summary>
        public bool LastClientSupportsMaxPayload { get; private set; }
        /// <summary>True when the last accepted ClientHello advertised <see cref="BringUpHandshake.ClientCapHostVersion"/>.</summary>
        public bool LastClientSupportsHostVersion { get; private set; }
        /// <summary>True when the last accepted ClientHello advertised <see cref="BringUpHandshake.ClientCapLogQuantCompact1"/>.</summary>
        public bool LastClientSupportsLogQuantCompact1 { get; private set; }

    private static void ConfigureHostSocket(UdpClient socket)
    {
        if (OperatingSystem.IsWindows())
        {
            // Disable SIO_UDP_CONNRESET so an ICMP Port Unreachable from a crashed/closed
            // client socket does not poison subsequent Receive/Send calls with ConnectionReset.
            const int SioUdpConnReset = -1744830452;
            try { socket.Client.IOControl(SioUdpConnReset, [0], null); } catch { }
        }
    }

    /// <summary>Binds the handshake port on all interfaces.</summary>
    public static BringUpHandshakeHost Create(int port = BringUpHandshake.DefaultPort, int canvasWidth = 0, int canvasHeight = 0,
        byte layout = BringUpHandshake.LayoutMono, byte focusXPct = 35, byte focusYPct = 35, byte periphPct = 30, byte focusMultPct = 100, bool chroma444 = false)
    {
        var socket = new UdpClient(port) { EnableBroadcast = false };
        ConfigureHostSocket(socket);
        return new BringUpHandshakeHost(socket, ((IPEndPoint)socket.Client.LocalEndPoint!).Port, SessionCrypto.GenerateKeyPair(),
            canvasWidth, canvasHeight, layout, focusXPct, focusYPct, periphPct, focusMultPct, chroma444);
    }

        /// <summary>Binds the handshake port on a specific address.</summary>
        public static BringUpHandshakeHost Create(IPAddress bindAddress, int port = BringUpHandshake.DefaultPort, int canvasWidth = 0, int canvasHeight = 0,
            byte layout = BringUpHandshake.LayoutMono, byte focusXPct = 35, byte focusYPct = 35, byte periphPct = 30, byte focusMultPct = 100, bool chroma444 = false)
        {
            var socket = new UdpClient(new IPEndPoint(bindAddress, port)) { EnableBroadcast = false };
            ConfigureHostSocket(socket);
                        return new BringUpHandshakeHost(socket, ((IPEndPoint)socket.Client.LocalEndPoint!).Port, SessionCrypto.GenerateKeyPair(),
                            canvasWidth, canvasHeight, layout, focusXPct, focusYPct, periphPct, focusMultPct, chroma444);
        }

    /// <summary>
    /// Blocks until a client says hello, then answers. Returns the client's endpoint and
    /// its public key.
    /// </summary>
    /// <param name="timeoutMs">How long to wait; throws <see cref="TimeoutException"/> after it.</param>
    /// <param name="log">Optional progress callback, for "waiting for client…" output.</param>
    public (IPEndPoint Client, byte[] ClientPublicKey) WaitForClient(
        int timeoutMs = 120_000,
        Action<string>? log = null)
    {
        var (client, key, _, _) = WaitForClientHello(timeoutMs, log);
        SendHostReply(client, _canvasWidth, _canvasHeight, _layout,
            _focusXPct, _focusYPct, _periphPct, _focusMultPct, _chroma444, log);
        return (client, key);
    }

    /// <summary>
    /// Waits for <see cref="BringUpHandshake.RoleClientHello"/> without replying yet,
    /// returning the client endpoint, public key, and any requested width/height/refresh hints.
    /// </summary>
    public (IPEndPoint Client, byte[] ClientPublicKey, int ReqWidth, int ReqHeight) WaitForClientHello(
        int timeoutMs = 120_000,
        Action<string>? log = null)
    {
        var (client, key, reqW, reqH, _) = WaitForClientHelloWithOptics(timeoutMs, log);
        return (client, key, reqW, reqH);
    }

    public (IPEndPoint Client, byte[] ClientPublicKey, int ReqWidth, int ReqHeight, ClientOpticsHint? Optics)
        WaitForClientHelloWithOptics(int timeoutMs = 120_000, Action<string>? log = null)
    {
        var (client, key, reqW, reqH, optics, _) = WaitForClientHelloWithHints(timeoutMs, log);
        return (client, key, reqW, reqH, optics);
    }

    public (IPEndPoint Client, byte[] ClientPublicKey, int ReqWidth, int ReqHeight, ClientOpticsHint? Optics, ClientDeviceHint? Device)
        WaitForClientHelloWithHints(int timeoutMs = 120_000, Action<string>? log = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        log?.Invoke($"waiting for a viewer on UDP {Port}");

        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (!_socket.Client.Poll(200_000, SelectMode.SelectRead)) continue;

            IPEndPoint remote = new(IPAddress.Any, 0);
            byte[] datagram;
            try
            {
                datagram = _socket.Receive(ref remote);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                continue;
            }
            if (_speedTestHost.TryHandlePacket(datagram, remote)) continue;
            if (TryHandleClientLogChunk(datagram, remote, log)) continue;
            if (!BringUpHandshake.TryRead(datagram, out var role, out var publicKey, out var reqW, out var reqH, out _,
                    out _, out _, out _, out _, out _, out var optics, out var device)) continue;
            if (role != BringUpHandshake.RoleClientHello) continue;
            if (IsDuplicateHello(remote, publicKey)) continue;

            _speedTestHost.StopActive();
            LastClientSupportsMaxPayload = datagram.Length >= BringUpHandshake.FullMtuProbeUdpPayloadSize;
            LastClientSupportsHostVersion = device?.SupportsHostVersion == true;
            LastClientSupportsLogQuantCompact1 = device?.SupportsLogQuantCompact1 == true;
            RememberAcceptedHello(remote, publicKey);
            return (remote, publicKey, reqW, reqH, optics, device);
        }

        throw new TimeoutException($"no viewer connected within {timeoutMs} ms on UDP {Port}");
    }

    /// <summary>
    /// Non-blocking poll for an incoming <see cref="BringUpHandshake.RoleClientHello"/> on the
    /// listening handshake socket. Returns true when a valid hello is ready to handle.
    /// </summary>
    public bool TryPollClientHello(
        out IPEndPoint client,
        out byte[] clientPublicKey,
        out int reqWidth,
        out int reqHeight) =>
        TryPollClientHello(out client, out clientPublicKey, out reqWidth, out reqHeight, out _, out _);

    public bool TryPollClientHello(
        out IPEndPoint client,
        out byte[] clientPublicKey,
        out int reqWidth,
        out int reqHeight,
        out ClientOpticsHint? optics) =>
        TryPollClientHello(out client, out clientPublicKey, out reqWidth, out reqHeight, out optics, out _);

    public bool TryPollClientHello(
        out IPEndPoint client,
        out byte[] clientPublicKey,
        out int reqWidth,
        out int reqHeight,
        out ClientOpticsHint? optics,
        out ClientDeviceHint? device) =>
        TryPollClientHello(out client, out clientPublicKey, out reqWidth, out reqHeight, out optics, out device, out _);

    public bool TryPollClientHello(
        out IPEndPoint client,
        out byte[] clientPublicKey,
        out int reqWidth,
        out int reqHeight,
        out ClientOpticsHint? optics,
        out ClientDeviceHint? device,
        out BringUpHandshake.ClientIdentity? identity)
    {
        client = null!;
        clientPublicKey = Array.Empty<byte>();
        reqWidth = 0;
        reqHeight = 0;
        optics = null;
        device = null;
        identity = null;
        if (_disposed)
            return false;

        if (_socket.Client.Poll(0, SelectMode.SelectRead))
        {
            IPEndPoint remote = new(IPAddress.Any, 0);
            byte[] datagram;
            try
            {
                datagram = _socket.Receive(ref remote);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                return false;
            }
            if (_speedTestHost.TryHandlePacket(datagram, remote))
                return false;
            if (TryHandleClientLogChunk(datagram, remote))
                return false;
            if (!BringUpHandshake.TryRead(datagram, out var role, out var publicKey, out var reqW, out var reqH, out _,
                    out _, out _, out _, out _, out _, out optics, out device, out identity))
                return false;
            if (role != BringUpHandshake.RoleClientHello)
                return false;
            if (IsDuplicateHello(remote, publicKey))
                return false;

            _speedTestHost.StopActive();
            LastHelloWasUsbTcp = false;
            LastClientSupportsMaxPayload = datagram.Length >= BringUpHandshake.FullMtuProbeUdpPayloadSize;
            LastClientSupportsHostVersion = device?.SupportsHostVersion == true;
            LastClientSupportsLogQuantCompact1 = device?.SupportsLogQuantCompact1 == true;
            RememberAcceptedHello(remote, publicKey);
            client = remote;
            clientPublicKey = publicKey;
            reqWidth = reqW;
            reqHeight = reqH;
            return true;
        }

        // Poll TCP listeners for Direct USB 3 (adb reverse) and private-LAN Ethernet connections.
        if (_tcpListener is not null && _tcpListener.TryAccept(out var accepted) && accepted is not null)
        {
            if (IsPrivateOrLinkLocalLan(accepted.RemoteEndPoint.Address))
            {
                _pendingTcpChannel?.Dispose();
                _pendingTcpChannel = accepted;
            }
            else
            {
                accepted.Dispose();
            }
        }
        if (_tcpControlListener is not null &&
            _tcpControlListener.TryAccept(out var acceptedCtrl, FramedTcpDatagramChannel.ControlSendBufferBytes) &&
            acceptedCtrl is not null)
        {
            if (IsPrivateOrLinkLocalLan(acceptedCtrl.RemoteEndPoint.Address))
            {
                _pendingTcpControlChannel?.Dispose();
                _pendingTcpControlChannel = acceptedCtrl;
            }
            else
            {
                acceptedCtrl.Dispose();
            }
        }

        if (_pendingTcpChannel is not null)
        {
            for (int iter = 0; iter < 64 && _pendingTcpChannel is not null; iter++)
            {
                int n = _pendingTcpChannel.TryReceiveDatagram(_tcpHandshakeBuf, timeoutMs: 0);
                if (n < 0)
                {
                    _pendingTcpChannel.Dispose();
                    _pendingTcpChannel = null;
                    LastHelloWasUsbTcp = false;
                    return false;
                }
                if (n == 0) break;

                var remote = _pendingTcpChannel.RemoteEndPoint;
                if (n >= 12 &&
                    _tcpHandshakeBuf[0] == (byte)'P' && _tcpHandshakeBuf[1] == (byte)'L' &&
                    _tcpHandshakeBuf[2] == (byte)'O' && _tcpHandshakeBuf[3] == (byte)'G')
                {
                    var plogChunk = _tcpHandshakeBuf.AsSpan(0, n).ToArray();
                    TryHandleClientLogChunk(plogChunk, remote, tcpReplyChannel: _pendingTcpChannel);
                    continue;
                }

                if (UdpSpeedTestHost.IsStartPacket(_tcpHandshakeBuf.AsSpan(0, n)))
                {
                    var rawClient = _pendingTcpChannel.DetachTcpClient();
                    var firstDatagram = _tcpHandshakeBuf.AsSpan(0, n).ToArray();
                    _pendingTcpChannel.Dispose();
                    _pendingTcpChannel = null;
                    LastHelloWasUsbTcp = false;
                    _ = _speedTestHost.HandleTcpSpeedTestAsync(rawClient, firstDatagram, CancellationToken.None);
                    return false;
                }

                if (!BringUpHandshake.TryRead(_tcpHandshakeBuf.AsSpan(0, n), out var role, out var publicKey,
                        out var reqW, out var reqH, out _, out _, out _, out _, out _, out _,
                        out optics, out device, out identity))
                    return false;
                if (role != BringUpHandshake.RoleClientHello)
                    return false;

                _speedTestHost.StopActive();
                LastHelloWasUsbTcp = true;
                LastClientSupportsMaxPayload = true;
                LastClientSupportsHostVersion = device?.SupportsHostVersion == true;
            LastClientSupportsLogQuantCompact1 = device?.SupportsLogQuantCompact1 == true;
                RememberAcceptedHello(remote, publicKey);
                client = remote;
                clientPublicKey = publicKey;
                reqWidth = reqW;
                reqHeight = reqH;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when <paramref name="remote"/> + <paramref name="publicKey"/> is the pair accepted
    /// within the last <see cref="DuplicateHelloWindowMs"/> — i.e. a retransmit of a hello the
    /// host has already answered, not a new client.
    /// </summary>
    private bool IsDuplicateHello(IPEndPoint remote, byte[] publicKey)
    {
        if (_lastAcceptedClient is null || _lastAcceptedKey is null) return false;
        if (Environment.TickCount64 - _lastAcceptedAtMs > DuplicateHelloWindowMs) return false;
        return _lastAcceptedClient.Equals(remote) && _lastAcceptedKey.AsSpan().SequenceEqual(publicKey);
    }

    private void RememberAcceptedHello(IPEndPoint remote, byte[] publicKey)
    {
        _lastAcceptedClient = remote;
        _lastAcceptedKey = publicKey;
        _lastAcceptedAtMs = Environment.TickCount64;
        var ip = remote.Address.IsIPv4MappedToIPv6 ? remote.Address.MapToIPv4() : remote.Address;
        _authorizedSpeedTestPeers[ip] = _lastAcceptedAtMs;
        _onAcceptedHello?.Invoke(ip);
    }

    /// <summary>Sends <see cref="BringUpHandshake.RoleHostReply"/> to <paramref name="remote"/>.</summary>
    public void SendHostReply(
        IPEndPoint remote, int canvasWidth, int canvasHeight, byte layout,
        byte focusXPct, byte focusYPct, byte periphPct, byte focusMultPct, bool chroma444,
        Action<string>? log = null,
        bool compositorFilter = true, bool clientLumaSharpen = true,
        bool smoothJitterBuffer = true,
        bool ycocg = false,
        string? streamerVersion = null,
        bool logQuantCompact1 = false,
        byte videoCodecId = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var baseLen = layout == BringUpHandshake.LayoutFoveated
            ? BringUpHandshake.Size + BringUpHandshake.FoveatedStreamingExtraSize
            : BringUpHandshake.Size + 1;
        var verToSend = LastClientSupportsHostVersion
            ? (streamerVersion ?? BringUpHandshake.GetStreamerVersionString())
            : null;
        var verUtf8Len = !string.IsNullOrWhiteSpace(verToSend)
            ? Math.Min(BringUpHandshake.MaxHostVersionBytes, System.Text.Encoding.UTF8.GetByteCount(verToSend.Trim()))
            : 0;
        var verTrailerLen = verUtf8Len > 0 ? (5 + verUtf8Len) : 0;
        var codecTrailerLen = videoCodecId != 0 ? BringUpHandshake.HostCodecTrailerSize : 0;
        var reply = new byte[baseLen + verTrailerLen + codecTrailerLen];
        BringUpHandshake.Write(reply.AsSpan(0, baseLen), BringUpHandshake.RoleHostReply, _ownKeys.PublicKey,
            canvasWidth, canvasHeight, layout, focusXPct, focusYPct, periphPct, focusMultPct,
            chroma444, compositorFilter, clientLumaSharpen, smoothJitterBuffer, ycocg, logQuantCompact1);
        if (verUtf8Len > 0)
        {
            BringUpHandshake.WriteHostVersionTrailer(reply.AsSpan(baseLen), verToSend);
        }
        if (codecTrailerLen > 0)
        {
            BringUpHandshake.WriteHostCodecTrailer(reply.AsSpan(baseLen + verTrailerLen), videoCodecId);
        }
        if (LastHelloWasUsbTcp && _pendingTcpChannel is not null)
        {
            _pendingTcpChannel.EnqueueSend(reply, isVideo: false);
            var via = _pendingTcpChannel.IsLoopbackPeer ? "USB" : "Ethernet TCP";
            log?.Invoke($"viewer connected via {via} ({remote})");
            return;
        }
        try
        {
            _socket.Send(reply, reply.Length, remote);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
        {
            return;
        }
        log?.Invoke($"viewer connected from {remote}");
    }

    /// <summary>
    /// Notifies <paramref name="remote"/> that its handshake was received and the PC streamer is
    /// waiting for the user to accept the pairing prompt on the PC screen.
    /// </summary>
    public void SendPairingPending(IPEndPoint remote)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var reply = new byte[BringUpHandshake.Size];
        BringUpHandshake.Write(reply, BringUpHandshake.RolePairingPending, _ownKeys.PublicKey, 0, 0, BringUpHandshake.LayoutMono);
        if (LastHelloWasUsbTcp && _pendingTcpChannel is not null)
        {
            _pendingTcpChannel.EnqueueSend(reply, isVideo: false);
            return;
        }
        try
        {
            _socket.Send(reply, reply.Length, remote);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pendingTcpControlChannel?.Dispose();
        _pendingTcpControlChannel = null;
        _tcpControlListener?.Dispose();
        _pendingTcpChannel?.Dispose();
        _pendingTcpChannel = null;
        _tcpListener?.Dispose();
        _speedTestHost.Dispose();
        _socket.Dispose();
    }
}

/// <summary>
/// Viewer-side handshake: announces itself and learns the streamer's public key.
/// </summary>
public sealed class BringUpHandshakeClient : IDisposable
{
    private readonly UdpClient _socket;
    private bool _disposed;

    private BringUpHandshakeClient(UdpClient socket, int port)
    {
        _socket = socket;
        Port = port;
    }

    /// <summary>
    /// Binds an ephemeral local port. The same socket then receives video, because the
    /// streamer replies and streams to this port.
    /// </summary>
    public static BringUpHandshakeClient Create()
    {
        var socket = new UdpClient(0) { EnableBroadcast = false };
        socket.Client.ReceiveBufferSize = 8 << 20;
        return new BringUpHandshakeClient(socket, ((IPEndPoint)socket.Client.LocalEndPoint!).Port);
    }

    public int Port { get; }

    /// <summary>The socket that will receive video once the handshake completes.</summary>
    public UdpClient Socket => _socket;

    /// <summary>
    /// Says hello to <paramref name="host"/> until it answers, then returns its public key.
    /// </summary>
    public byte[] Connect(IPEndPoint host, int timeoutMs = 20_000, Action<string>? log = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var own = SessionCrypto.GenerateKeyPair();
        var hello = new byte[BringUpHandshake.Size];
        BringUpHandshake.Write(hello, BringUpHandshake.RoleClientHello, own.PublicKey);

        var deadline = Environment.TickCount64 + timeoutMs;
        log?.Invoke($"saying hello to {host}, local port {Port}");

        while (Environment.TickCount64 < deadline)
        {
            _socket.Send(hello, hello.Length, host);

            // Wait briefly for a reply between retries, so a streamer that is still starting
            // up is handled without the caller retrying by hand.
            var retryDeadline = Environment.TickCount64 + 500;
            while (Environment.TickCount64 < retryDeadline)
            {
                if (!_socket.Client.Poll(50_000, SelectMode.SelectRead)) continue;

                IPEndPoint remote = new(IPAddress.Any, 0);
                var datagram = _socket.Receive(ref remote);
                if (!BringUpHandshake.TryRead(datagram, out var role, out var publicKey, out var width, out var height, out var layout)) continue;
                if (role != BringUpHandshake.RoleHostReply) continue;

                log?.Invoke($"streamer answered from {remote}, canvas {width}x{height}" +
                    (layout == BringUpHandshake.LayoutSideBySide ? " (side-by-side stereo)" : " (mono)"));
                _ownKeys = own;
                CanvasWidth = width;
                CanvasHeight = height;
                Layout = layout;
                return publicKey;
            }
        }

        throw new TimeoutException($"the streamer at {host} did not answer within {timeoutMs} ms");
    }

    /// <summary>The streamer's canvas width, as announced in its reply.</summary>
    public int CanvasWidth { get; private set; }

    /// <summary>The streamer's canvas height, as announced in its reply.</summary>
    public int CanvasHeight { get; private set; }

    /// <summary>
    /// How the canvas carries the two eyes, as announced in the reply. The PC viewer shows the
    /// whole canvas either way; a stereo-aware viewer uses this to split it.
    /// </summary>
    public byte Layout { get; private set; } = BringUpHandshake.LayoutMono;

    /// <summary>The viewer's own keypair, set once <see cref="Connect"/> succeeds.</summary>
    public X25519KeyPair OwnKeys =>
        _ownKeys ?? throw new InvalidOperationException("Connect must succeed before OwnKeys is available");
    private X25519KeyPair? _ownKeys;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _socket.Dispose();
    }
}