// Expected values here were produced by an independent Python implementation written from
// docs/protocol.md (scratchpad vectors.py), not from the C# under test, so a disagreement means one of the
// two readings of the SDK is wrong.

namespace RuScales.Protocol.Tests;

public class VendorEncodingTests
{
    [Theory]
    [InlineData(95.0, 9500)]
    [InlineData(180.0, 18000)]
    [InlineData(0.145, 15)] // the +0.005 nudge rounds this up; a plain truncation would give 14
    [InlineData(80.999, 8100)]
    public void WeightCentikg_applies_the_vendors_rounding_nudge(double kilograms, int expected)
    {
        Assert.Equal(VendorEncoding.UInt16Le(expected), VendorEncoding.WeightCentikg(kilograms));
    }

    [Fact]
    public void WeightCentikg_is_little_endian()
    {
        // 9500 = 0x251C
        Assert.Equal("1C25", VendorEncoding.ToHex(VendorEncoding.WeightCentikg(95.0)));
    }

    [Fact]
    public void AsciiPadded_pads_on_the_right_to_a_fixed_width()
    {
        var padded = VendorEncoding.AsciiPadded("ryan", 8);
        Assert.Equal("7279616E00000000", VendorEncoding.ToHex(padded));
    }

    [Fact]
    public void AsciiPadded_truncates_rather_than_overflowing()
    {
        // autoPadZero returns substring(0, width) when the input is longer.
        Assert.Equal(4, VendorEncoding.AsciiPadded("ryan-tregea", 4).Length);
        Assert.Equal("7279616E", VendorEncoding.ToHex(VendorEncoding.AsciiPadded("ryan-tregea", 4)));
    }

    [Fact]
    public void AsciiPadded_of_nothing_is_all_zeroes()
    {
        Assert.All(VendorEncoding.AsciiPadded(null, 64), b => Assert.Equal(0, b));
        Assert.All(VendorEncoding.AsciiPadded("", 64), b => Assert.Equal(0, b));
    }

    [Fact]
    public void AbsentIdFf_is_sixty_four_FF_bytes()
    {
        var id = VendorEncoding.AbsentIdFf();
        Assert.Equal(64, id.Length);
        Assert.All(id, b => Assert.Equal(0xFF, b));
    }

    [Fact]
    public void Chunk_fills_frames_to_the_mtu_and_numbers_them()
    {
        var payload = new byte[UserRecord.FullLength];
        Random.Shared.NextBytes(payload);

        var chunks = VendorEncoding.Chunk(payload, VendorEncoding.DefaultMtu);

        // 983 bytes at 242 per frame.
        Assert.Equal(5, chunks.Count);
        Assert.All(chunks.Take(4), c => Assert.Equal(VendorEncoding.DefaultMtu, c.Length));
        Assert.Equal(983 - 4 * 242 + 2, chunks[^1].Length);

        for (var i = 0; i < chunks.Count; i++)
        {
            Assert.Equal(0x00, chunks[i][0]);
            Assert.Equal(i, chunks[i][1]);
        }
    }

    [Fact]
    public void Chunk_and_Reassemble_round_trip()
    {
        var payload = new byte[1000];
        Random.Shared.NextBytes(payload);
        Assert.Equal(payload, VendorEncoding.Reassemble(VendorEncoding.Chunk(payload, 64)));
    }

    [Fact]
    public void Chunk_refuses_a_payload_that_would_overflow_the_index_byte()
    {
        // 256 chunks is the most a one-byte index can address.
        Assert.Throws<ArgumentException>(() => VendorEncoding.Chunk(new byte[2 * 257], 4));
    }

    [Fact]
    public void Xor_is_the_running_xor_of_every_byte()
    {
        Assert.Equal(0x00, VendorEncoding.Xor([0xAA, 0xAA]));
        Assert.Equal(0xFF, VendorEncoding.Xor([0x0F, 0xF0]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(244)]
    [InlineData(65535)]
    public void UInt16Le_round_trips(int value)
    {
        Assert.Equal(value, VendorEncoding.ReadUInt16Le(VendorEncoding.UInt16Le(value), 0));
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1795590000u)]
    [InlineData(uint.MaxValue)]
    public void UInt32Le_round_trips(uint value)
    {
        Assert.Equal(value, VendorEncoding.ReadUInt32Le(VendorEncoding.UInt32Le(value), 0));
    }
}
