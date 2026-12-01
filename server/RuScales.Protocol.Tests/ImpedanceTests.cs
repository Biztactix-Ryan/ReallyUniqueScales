namespace RuScales.Protocol.Tests;

public class ImpedanceTests
{
    // Expected values from the independent Python implementation of §5.1.
    [Theory]
    [InlineData(0x12345678u, 9012)]
    [InlineData(0x0A1B2C3Du, 43913)]
    [InlineData(0xFFFFFFFFu, 61937)]
    [InlineData(0x00000000u, 0)]
    [InlineData(0x5A7C0014u, 44028)]
    public void DecodeDeciOhm_matches_the_reference(uint encoded, int expected)
    {
        Assert.Equal(expected, Impedance.DecodeDeciOhm(encoded));
    }

    [Fact]
    public void DecodeOhms_is_tenths()
    {
        // 0x00725EA0 decodes to 48 tenths.
        Assert.Equal(4.8, Impedance.DecodeOhms(0x00725EA0), 9);
    }

    // The encoder's exact words, from the same reference. The encoding is not injective, so this pins our
    // choice of the free parameters rather than the scale's.
    [Theory]
    [InlineData(48, 0x00725EA0u)]
    [InlineData(320, 0x007359A0u)]
    [InlineData(5200, 0x017658A0u)]
    [InlineData(6999, 0x017D58A3u)]
    public void EncodeDeciOhm_matches_the_reference(int deciOhm, uint expected)
    {
        Assert.Equal(expected, Impedance.EncodeDeciOhm((ushort)deciOhm));
    }

    [Fact]
    public void Encode_then_decode_round_trips_across_the_whole_range()
    {
        for (var z = 0; z <= ushort.MaxValue; z += 7)
            Assert.Equal((ushort)z, Impedance.DecodeDeciOhm(Impedance.EncodeDeciOhm((ushort)z)));
    }

    [Fact]
    public void Round_trip_holds_for_any_choice_of_the_free_parameters()
    {
        foreach (var a in new byte[] { 0x00, 0x01, 0x5A, 0xFF })
            foreach (var b in new byte[] { 0x0, 0x7, 0xF })
                foreach (var spare in new byte[] { 0x0, 0x9 })
                {
                    var word = Impedance.EncodeDeciOhm(1234, a, b, spare);
                    Assert.Equal(1234, Impedance.DecodeDeciOhm(word));
                }
    }

    [Fact]
    public void DecodePairs_maps_frame_order_to_segments()
    {
        // Frame and history order is 20/100 kHz pairs: right arm, left arm, trunk, right leg, left leg.
        var words = new[]
        {
            Impedance.EncodeDeciOhm(5200), Impedance.EncodeDeciOhm(4600), // right arm 520.0 / 460.0 ohm
            Impedance.EncodeDeciOhm(5150), Impedance.EncodeDeciOhm(4550), // left arm
            Impedance.EncodeDeciOhm(480), Impedance.EncodeDeciOhm(420),   // trunk
            Impedance.EncodeDeciOhm(3000), Impedance.EncodeDeciOhm(2650), // right leg
            Impedance.EncodeDeciOhm(3020), Impedance.EncodeDeciOhm(2660), // left leg
        };

        var set = Impedance.DecodePairs(words);

        Assert.Equal(520.0, set.RightArm20, 9);
        Assert.Equal(460.0, set.RightArm100, 9);
        Assert.Equal(515.0, set.LeftArm20, 9);
        Assert.Equal(455.0, set.LeftArm100, 9);
        Assert.Equal(48.0, set.Trunk20, 9);
        Assert.Equal(42.0, set.Trunk100, 9);
        Assert.Equal(300.0, set.RightLeg20, 9);
        Assert.Equal(265.0, set.RightLeg100, 9);
        Assert.Equal(302.0, set.LeftLeg20, 9);
        Assert.Equal(266.0, set.LeftLeg100, 9);
    }

    [Fact]
    public void DecodePairs_rejects_a_short_set()
    {
        Assert.Throws<ArgumentException>(() => Impedance.DecodePairs(new uint[9]));
    }

    [Fact]
    public void InAlgorithmOrder_is_all_five_at_20kHz_then_all_five_at_100kHz()
    {
        var set = new ImpedanceSet(520, 515, 48, 300, 302, 460, 455, 42, 265, 266);
        Assert.Equal([520, 515, 48, 300, 302, 460, 455, 42, 265, 266], set.InAlgorithmOrder());
    }

    [Fact]
    public void IsPlausible_follows_the_cores_input_checks()
    {
        // Limbs 100-700 ohm, trunk 5-100 ohm (§5.2).
        var good = new ImpedanceSet(520, 515, 48, 300, 302, 460, 455, 42, 265, 266);
        Assert.True(good.IsPlausible());

        Assert.False((good with { Trunk20 = 150 }).IsPlausible());
        Assert.False((good with { RightArm20 = 80 }).IsPlausible());
        Assert.False((good with { LeftLeg100 = 900 }).IsPlausible());
    }
}
