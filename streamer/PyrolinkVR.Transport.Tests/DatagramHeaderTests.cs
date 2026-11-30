using PyrolinkVR.Protocol;
using Xunit;

namespace PyrolinkVR.Transport.Tests;

public class DatagramHeaderTests
{
    private const byte Version = 1;

    private static DatagramHeader Sample() => new()
    {
        Version = Version,
        Channel = Channel.Video,
        Flags = DatagramFlags.Fragment,
        SessionId = 0xDEADBEEF,
        Sequence = 123456,
        FrameIndex = 98765,
        FragmentIndex = 3,
        FragmentCount = 1488,
    };

    [Fact]
    public void Size_Is20Bytes()
    {
        Assert.Equal(20, DatagramHeader.Size);
    }

    [Fact]
    public void RoundTrips()
    {
        var original = Sample();
        var buffer = new byte[DatagramHeader.Size];
        original.WriteTo(buffer);

        Assert.True(DatagramHeader.TryRead(buffer, Version, out var parsed));
        Assert.Equal(original, parsed);
        Assert.Equal(0xDEADBEEF, parsed.SessionId);
        Assert.Equal(1488, parsed.FragmentCount);
    }

    [Fact]
    public void Layout_IsLittleEndianAtFixedOffsets()
    {
        var buffer = new byte[DatagramHeader.Size];
        Sample().WriteTo(buffer);

        Assert.Equal(0xA7, buffer[0]);
        Assert.Equal(Version, buffer[1]);
        Assert.Equal((byte)Channel.Video, buffer[2]);
        Assert.Equal((byte)DatagramFlags.Fragment, buffer[3]);
        // session_id at 4, little-endian
        Assert.Equal(0xEF, buffer[4]);
        Assert.Equal(0xBE, buffer[5]);
        Assert.Equal(0xAD, buffer[6]);
        Assert.Equal(0xDE, buffer[7]);
        // fragment_index at 16, fragment_count at 18
        Assert.Equal(3, buffer[16]);
        Assert.Equal(0, buffer[17]);
        Assert.Equal(1488 & 0xFF, buffer[18]);
        Assert.Equal(1488 >> 8, buffer[19]);
    }

    [Fact]
    public void RejectsWrongMagic()
    {
        var buffer = new byte[DatagramHeader.Size];
        Sample().WriteTo(buffer);
        buffer[0] = 0x00;
        Assert.False(DatagramHeader.TryRead(buffer, Version, out _));
    }

    [Fact]
    public void RejectsWrongVersion()
    {
        var buffer = new byte[DatagramHeader.Size];
        Sample().WriteTo(buffer);
        Assert.False(DatagramHeader.TryRead(buffer, expectedVersion: 2, out _));
    }

    [Fact]
    public void RejectsShortBuffer()
    {
        Assert.False(DatagramHeader.TryRead(new byte[19], Version, out _));
        Assert.False(DatagramHeader.TryRead(ReadOnlySpan<byte>.Empty, Version, out _));
    }

    [Fact]
    public void RejectsReservedFlagBits()
    {
        var buffer = new byte[DatagramHeader.Size];
        Sample().WriteTo(buffer);
        buffer[3] |= 0b1000_0000;
        Assert.False(DatagramHeader.TryRead(buffer, Version, out _));
    }

    [Theory]
    [InlineData(0, 0)]      // zero fragments is invalid
    [InlineData(5, 5)]      // index == count is out of range
    [InlineData(2000, 1488)] // index beyond count
    public void RejectsFragmentIndexOutOfRange(ushort index, ushort count)
    {
        var header = Sample() with { FragmentIndex = index, FragmentCount = count };
        var buffer = new byte[DatagramHeader.Size];
        header.WriteTo(buffer);
        Assert.False(DatagramHeader.TryRead(buffer, Version, out _));
    }

    [Fact]
    public void NonFragment_IgnoresFragmentFields()
    {
        // Tracking and control are usually single-datagram; the fragment fields
        // are then unused and must not be validated.
        var header = new DatagramHeader
        {
            Version = Version,
            Channel = Channel.Tracking,
            Flags = DatagramFlags.None,
            FragmentCount = 0,
        };
        var buffer = new byte[DatagramHeader.Size];
        header.WriteTo(buffer);

        Assert.True(DatagramHeader.TryRead(buffer, Version, out var parsed));
        Assert.False(parsed.IsFragment);
        Assert.Equal(Channel.Tracking, parsed.Channel);
    }

    [Fact]
    public void LastFragment_IsDetected()
    {
        var header = Sample() with { FragmentIndex = 1487, FragmentCount = 1488 };
        Assert.True(header.IsLastFragment);
    }

    [Fact]
    public void SafePayload_PlusHeaders_FitsAMTU()
    {
        // 1400 payload + 20 protocol + 28 IPv4/UDP = 1448, inside 1500.
        Assert.True(DatagramHeader.SafePayloadSize + DatagramHeader.Size + 28 <= 1500);
        // The tuned maximum also fits, but with less slack.
        Assert.True(DatagramHeader.MaxPayloadSize + DatagramHeader.Size + 28 <= 1500);
    }

    [Fact]
    public void SequenceAndFrameIndex_SurviveFullUIntRange()
    {
        var header = Sample() with { Sequence = uint.MaxValue, FrameIndex = uint.MaxValue - 1 };
        var buffer = new byte[DatagramHeader.Size];
        header.WriteTo(buffer);

        Assert.True(DatagramHeader.TryRead(buffer, Version, out var parsed));
        Assert.Equal(uint.MaxValue, parsed.Sequence);
        Assert.Equal(uint.MaxValue - 1, parsed.FrameIndex);
    }

    [Fact]
    public void MaxFragmentCount_RoundTrips()
    {
            // 2976 fragments at the 3 Gbps stretch profile must fit in the low 12 bits.
        var header = Sample() with { FragmentIndex = 2975, FragmentCount = 2976 };
        var buffer = new byte[DatagramHeader.Size];
        header.WriteTo(buffer);

        Assert.True(DatagramHeader.TryRead(buffer, Version, out var parsed));
        Assert.Equal(2976, parsed.FragmentCount);
        Assert.True(parsed.IsLastFragment);
    }

        // ---- view_index packing (multi-view video) ---------------------------

        [Fact]
        public void ViewIndex_RoundTripsAndDoesNotDisturbFragmentCount()
        {
            // Four views per frame: focus/peripheral x left/right.
            for (byte view = 0; view <= 3; view++)
            {
                var header = Sample() with { ViewIndex = view, FragmentIndex = 10, FragmentCount = 1488 };
                var buffer = new byte[DatagramHeader.Size];
                header.WriteTo(buffer);

                Assert.True(DatagramHeader.TryRead(buffer, Version, out var parsed));
                Assert.Equal(view, parsed.ViewIndex);
                Assert.Equal(1488, parsed.FragmentCount);
                Assert.Equal(10, parsed.FragmentIndex);
            }
        }

        [Fact]
        public void ViewIndexAndFragmentCount_ShareTheLastUInt16()
        {
            var header = Sample() with { ViewIndex = 0x0A, FragmentCount = 0x0123 };
            var buffer = new byte[DatagramHeader.Size];
            header.WriteTo(buffer);

            // Low 12 bits = count, high 4 bits = view.
            var packed = (ushort)(buffer[18] | (buffer[19] << 8));
            Assert.Equal(0x0123, packed & 0x0FFF);
            Assert.Equal(0x0A, packed >> 12);
        }

        [Fact]
        public void HeaderSize_IsUnchangedByTheViewIndex()
        {
            // Packing into the existing field is what keeps the header at 20 bytes;
            // growing it would re-base every offset and change the bandwidth model.
            Assert.Equal(20, DatagramHeader.Size);
            Assert.Equal(0x0FFF, DatagramHeader.MaxFragmentsPerView);
            Assert.Equal(0x0F, DatagramHeader.MaxViewIndex);
        }

        [Fact]
        public void MaxViewIndex_RoundTrips()
        {
            var header = Sample() with { ViewIndex = DatagramHeader.MaxViewIndex };
            var buffer = new byte[DatagramHeader.Size];
            header.WriteTo(buffer);
            Assert.True(DatagramHeader.TryRead(buffer, Version, out var parsed));
            Assert.Equal(DatagramHeader.MaxViewIndex, parsed.ViewIndex);
        }

        [Fact]
        public void OutOfRangeViewIndex_IsRejectedOnWrite()
        {
            var header = Sample() with { ViewIndex = 16 };
            Assert.Throws<ArgumentOutOfRangeException>(() => header.WriteTo(new byte[DatagramHeader.Size]));
        }

        [Fact]
        public void OutOfRangeFragmentCount_IsRejectedOnWrite()
        {
            // 4096 would collide with the view index bits.
            var header = Sample() with { FragmentCount = 4096 };
            Assert.Throws<ArgumentOutOfRangeException>(() => header.WriteTo(new byte[DatagramHeader.Size]));
        }

        [Fact]
        public void StretchProfileStillFitsThePackedFragmentCount()
        {
            // 2976 fragments per frame is the 3 Gbps worst case; it must fit in 12 bits.
            Assert.True(2976 <= DatagramHeader.MaxFragmentsPerView);
        }
    }