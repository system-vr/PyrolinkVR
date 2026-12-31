using PyrolinkVR.Platform;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

/// <summary>
/// Covers the platform-neutral audio seams: the wire format every backend must agree on, and
/// the factory's contract of returning null with a reason rather than throwing.
/// </summary>
public sealed class AudioBackendTests
{
    [Fact]
    public void Header_is_little_endian_and_eight_bytes()
    {
        Span<byte> buffer = stackalloc byte[AudioFormat.HeaderSize];
        var written = AudioFormat.WriteHeader(buffer, 48000, 2, 0);

        Assert.Equal(8, written);
        Assert.Equal(0x80, buffer[0]); // 48000 = 0x0000BB80
        Assert.Equal(0xBB, buffer[1]);
        Assert.Equal(0x00, buffer[2]);
        Assert.Equal(0x00, buffer[3]);
        Assert.Equal(2, buffer[4]);
        Assert.Equal(0, buffer[5]);
        Assert.Equal(0, buffer[6]);
        Assert.Equal(0, buffer[7]);
    }

    [Fact]
    public void Header_carries_flags_in_the_high_half_of_the_last_word()
    {
        Span<byte> buffer = stackalloc byte[AudioFormat.HeaderSize];
        AudioFormat.WriteHeader(buffer, 44100, 1, 0x0102);

        Assert.Equal(0x44, buffer[0]); // 44100 = 0x0000AC44
        Assert.Equal(0xAC, buffer[1]);
        Assert.Equal(1, buffer[4]);
        Assert.Equal(0x02, buffer[6]);
        Assert.Equal(0x01, buffer[7]);
    }

    [Fact]
    public void Header_reports_zero_for_a_buffer_that_cannot_hold_it()
    {
        // A caller treats 0 as "drop this chunk", so a short buffer must not throw on the
        // audio thread.
        Span<byte> tooSmall = stackalloc byte[AudioFormat.HeaderSize - 1];
        Assert.Equal(0, AudioFormat.WriteHeader(tooSmall));
    }

    [Fact]
    public void Wire_format_constants_match_the_documented_layout()
    {
        Assert.Equal(48000, AudioFormat.SampleRate);
        Assert.Equal(2, AudioFormat.CaptureChannels);
        Assert.Equal(1, AudioFormat.RenderChannels);
        Assert.Equal(16, AudioFormat.BitsPerSample);
        Assert.Equal(4, AudioFormat.CaptureBlockAlign);
        Assert.Equal(2, AudioFormat.RenderBlockAlign);
        Assert.Equal(8, AudioFormat.HeaderSize);
    }

    [Fact]
    public void Wasapi_constants_are_the_shared_wire_format()
    {
        // The WASAPI path predates the seam; these must not drift apart from AudioFormat.
        Assert.Equal(AudioFormat.SampleRate, WasapiLoopbackCapture.SampleRate);
        Assert.Equal(AudioFormat.CaptureChannels, WasapiLoopbackCapture.Channels);
        Assert.Equal(AudioFormat.CaptureBlockAlign, WasapiLoopbackCapture.BlockAlign);
        Assert.Equal(AudioFormat.HeaderSize, WasapiLoopbackCapture.HeaderSize);
        Assert.Equal(AudioFormat.RenderChannels, WasapiAudioRenderer.Channels);
        Assert.Equal(AudioFormat.RenderBlockAlign, WasapiAudioRenderer.BlockAlign);
    }

    [Fact]
    public void Wasapi_header_writer_agrees_with_the_shared_writer()
    {
        Span<byte> viaWasapi = stackalloc byte[AudioFormat.HeaderSize];
        Span<byte> viaShared = stackalloc byte[AudioFormat.HeaderSize];

        WasapiLoopbackCapture.WritePacketHeader(viaWasapi, 48000, 2, 0);
        AudioFormat.WriteHeader(viaShared, 48000, 2, 0);

        Assert.Equal(viaShared.ToArray(), viaWasapi.ToArray());
    }

    [Fact]
    public void Capture_factory_returns_a_reason_instead_of_throwing_when_unavailable()
    {
        // On a machine with no audio backend this returns null; on Windows it starts a real
        // capture. Either way it must not throw, and a null result must carry a reason.
        var capture = AudioBackendFactory.TryStartCapture(_ => { }, out var reason);
        try
        {
            if (capture is null) Assert.False(string.IsNullOrWhiteSpace(reason));
            else Assert.False(string.IsNullOrWhiteSpace(capture.Description));
        }
        finally
        {
            capture?.Dispose();
        }
    }

    [Fact]
    public void Renderer_factory_returns_a_reason_instead_of_throwing_when_unavailable()
    {
        var renderer = AudioBackendFactory.TryStartRenderer(out var reason);
        try
        {
            if (renderer is null) Assert.False(string.IsNullOrWhiteSpace(reason));
            else Assert.False(string.IsNullOrWhiteSpace(renderer.Description));
        }
        finally
        {
            renderer?.Dispose();
        }
    }

    [Fact]
    public void Device_listing_never_returns_null()
    {
        // The GUI binds this straight to a combo box, so an empty list is the contract on a
        // platform with no backend rather than a null it would have to guard.
        Assert.NotNull(AudioBackendFactory.ListOutputDevices());
    }

    [Fact]
    public void Renderer_drops_a_packet_that_carries_only_a_header()
    {
        // PushPacket strips the header; a header-only packet has no PCM and must be ignored
        // rather than queued as an empty write.
        var renderer = AudioBackendFactory.TryStartRenderer(out _);
        if (renderer is null) return; // no backend on this machine

        try
        {
            Span<byte> headerOnly = stackalloc byte[AudioFormat.HeaderSize];
            AudioFormat.WriteHeader(headerOnly);
            renderer.PushPacket(headerOnly); // must not throw
        }
        finally
        {
            renderer.Dispose();
        }
    }

    [Fact]
    public void AudioOutputModeCodec_RoundTripsAndDefaultsCleanly()
    {
        Assert.Equal("headset", AudioOutputModeCodec.ToToken(AudioOutputMode.HeadsetOnly));
        Assert.Equal("both", AudioOutputModeCodec.ToToken(AudioOutputMode.HeadsetAndPc));
        Assert.Equal("pc", AudioOutputModeCodec.ToToken(AudioOutputMode.PcOnly));

        Assert.Equal(AudioOutputMode.HeadsetOnly, AudioOutputModeCodec.Parse("headset"));
        Assert.Equal(AudioOutputMode.HeadsetOnly, AudioOutputModeCodec.Parse("headset_only"));
        Assert.Equal(AudioOutputMode.HeadsetAndPc, AudioOutputModeCodec.Parse("both"));
        Assert.Equal(AudioOutputMode.PcOnly, AudioOutputModeCodec.Parse("pc"));
        Assert.Equal(AudioOutputMode.PcOnly, AudioOutputModeCodec.Parse("none"));
        Assert.Equal(AudioOutputMode.HeadsetAndPc, AudioOutputModeCodec.Parse(null));
        Assert.Equal(AudioOutputMode.HeadsetAndPc, AudioOutputModeCodec.Parse("unknown"));
    }

    [Fact]
    public void EndpointMuteGuard_MutesAndRestores_OnlyWhenNotPreviouslyMuted()
    {
        // Case A: initially unmuted -> mutes on Engage, restores on first Dispose, idempotent on second Dispose.
        bool mutedA = false;
        var callsA = new List<bool>();
        var guardA = new EndpointMuteGuard(() => mutedA, v => { mutedA = v; callsA.Add(v); });
        guardA.Engage();
        Assert.True(mutedA);
        Assert.True(guardA.DidMute);
        guardA.Dispose();
        Assert.False(mutedA);
        guardA.Dispose();
        Assert.Equal(new[] { true, false }, callsA);

        // Case B: already muted by user -> does NOT mute and does NOT unmute on Dispose.
        var callsB = new List<bool>();
        var guardB = new EndpointMuteGuard(() => true, v => callsB.Add(v));
        guardB.Engage();
        Assert.False(guardB.DidMute);
        guardB.Dispose();
        Assert.Empty(callsB);
    }

    [Fact]
    public void AudioBackendFactory_PcOnly_ReturnsNullCapture()
    {
        var capture = AudioBackendFactory.TryStartCapture(_ => { }, out var reason, null, AudioOutputMode.PcOnly);
        Assert.Null(capture);
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Fact]
    public void PipeWireAudioDevices_ParseNodes_ignores_null_or_non_object_entries()
    {
        const string json = """
        [
          null,
          42,
          { "type": 123 },
          { "type": "PipeWire:Interface:Node", "info": null },
          { "type": "PipeWire:Interface:Node", "info": { "props": null } },
          { "type": "PipeWire:Interface:Node", "info": { "props": { "media.class": "Audio/Sink", "node.name": "valid_sink", "node.description": "Valid Sink" } } }
        ]
        """;

        var nodes = PipeWireAudioDevices.ParseNodes(json);
        var only = Assert.Single(nodes);
        Assert.Equal("valid_sink", only.Name);
        Assert.Equal("Valid Sink", only.Description);
        Assert.True(only.IsSink);
    }
}
