namespace RuScales.Protocol.Tests;

public class ScaleStateTests
{
    [Fact]
    public void Weight_bits_pick_one_state_in_the_sdks_order()
    {
        Assert.Equal(WeightState.Live, ScaleState.Decode(0x00, 0x00).Weight);
        Assert.Equal(WeightState.Stable, ScaleState.Decode(0x04, 0x00).Weight);
        Assert.Equal(WeightState.Overweight, ScaleState.Decode(0x08, 0x00).Weight);
        Assert.Equal(WeightState.Off, ScaleState.Decode(0x0C, 0x00).Weight);
    }

    [Fact]
    public void Impedance_bits_decode()
    {
        Assert.Equal(ImpedanceState.NotMeasured, ScaleState.Decode(0x00, 0x00).Impedance);
        Assert.Equal(ImpedanceState.Measuring, ScaleState.Decode(0x10, 0x00).Impedance);
        Assert.Equal(ImpedanceState.Succeeded, ScaleState.Decode(0x20, 0x00).Impedance);
        Assert.Equal(ImpedanceState.Failed, ScaleState.Decode(0x30, 0x00).Impedance);
    }

    [Fact]
    public void Heart_rate_bits_decode()
    {
        Assert.Equal(HeartRateState.NotMeasured, ScaleState.Decode(0x00, 0x00).HeartRate);
        Assert.Equal(HeartRateState.Measuring, ScaleState.Decode(0x40, 0x00).HeartRate);
        Assert.Equal(HeartRateState.Succeeded, ScaleState.Decode(0x80, 0x00).HeartRate);
        Assert.Equal(HeartRateState.Failed, ScaleState.Decode(0xC0, 0x00).HeartRate);
    }

    [Fact]
    public void Foot_length_bits_decode_in_the_sdks_overlapping_order()
    {
        Assert.Equal(FootLengthState.NotMeasured, ScaleState.Decode(0x00, 0x00).FootLength);
        Assert.Equal(FootLengthState.Preparing, ScaleState.Decode(0x00, 0x04).FootLength);
        Assert.Equal(FootLengthState.Measuring, ScaleState.Decode(0x00, 0x08).FootLength);
        Assert.Equal(FootLengthState.Succeeded, ScaleState.Decode(0x00, 0x0C).FootLength);
        Assert.Equal(FootLengthState.Failed, ScaleState.Decode(0x00, 0x10).FootLength);
    }

    [Fact]
    public void Ecg_bits_decode()
    {
        Assert.Equal(EcgState.NotMeasured, ScaleState.Decode(0x00, 0x00).Ecg);
        Assert.Equal(EcgState.Measuring, ScaleState.Decode(0x00, 0x01).Ecg);
        Assert.Equal(EcgState.Succeeded, ScaleState.Decode(0x00, 0x02).Ecg);
        Assert.Equal(EcgState.Failed, ScaleState.Decode(0x00, 0x03).Ecg);
    }

    [Fact]
    public void Completion_and_power_off_are_their_own_bits()
    {
        Assert.True(ScaleState.Decode(0x00, 0x80).MeasurementComplete);
        Assert.False(ScaleState.Decode(0x00, 0x00).MeasurementComplete);
        Assert.True(ScaleState.Decode(0x00, 0x40).PoweringOff);
    }

    [Fact]
    public void Zero_capture_and_calibration_are_the_low_bits_of_state_a()
    {
        Assert.True(ScaleState.Decode(0x01, 0x00).ZeroCaptured);
        Assert.True(ScaleState.Decode(0x02, 0x00).CalibrationMode);
    }
}

public class MeasurementParserTests
{
    /// <summary>A weight frame: kind, length, the two state bytes, weight, unit, heart rate.</summary>
    private static byte[] WeightFrame(byte stateA, byte stateB, double kg, byte unit = 0, byte heartRate = 0)
    {
        var payload = VendorEncoding.Concat(
            [stateA, stateB],
            VendorEncoding.WeightCentikg(kg),
            [unit, heartRate],
            new byte[8]); // the trailing fields this model does not use
        return TorreCommands.Build(0x01, payload);
    }

    [Fact]
    public void A_stable_weight_frame_parses()
    {
        var frame = MeasurementParser.Parse(WeightFrame(0x04, 0x00, 95.0));

        var weight = Assert.IsType<MeasurementFrame.Weight>(frame);
        Assert.Equal(95.0, weight.WeightKg, 9);
        Assert.Equal(WeightState.Stable, weight.State.Weight);
        Assert.Equal(TorreCommands.DisplayUnit.Kilograms, weight.DisplayUnit);
        Assert.Null(weight.HeartRate);
    }

    [Fact]
    public void A_heart_rate_of_zero_or_FF_means_not_measured()
    {
        var zero = Assert.IsType<MeasurementFrame.Weight>(
            MeasurementParser.Parse(WeightFrame(0x04, 0x00, 95.0, heartRate: 0x00)));
        var ff = Assert.IsType<MeasurementFrame.Weight>(
            MeasurementParser.Parse(WeightFrame(0x04, 0x00, 95.0, heartRate: 0xFF)));
        var real = Assert.IsType<MeasurementFrame.Weight>(
            MeasurementParser.Parse(WeightFrame(0x84, 0x00, 95.0, heartRate: 62)));

        Assert.Null(zero.HeartRate);
        Assert.Null(ff.HeartRate);
        Assert.Equal(62, real.HeartRate);
    }

    [Fact]
    public void The_display_unit_byte_is_surfaced()
    {
        var frame = Assert.IsType<MeasurementFrame.Weight>(
            MeasurementParser.Parse(WeightFrame(0x04, 0x00, 95.0, unit: 1)));
        Assert.Equal(TorreCommands.DisplayUnit.Pounds, frame.DisplayUnit);
    }

    [Fact]
    public void Frames_01_11_19_and_0D_are_all_weight_frames()
    {
        foreach (var kind in new byte[] { 0x01, 0x11, 0x19, 0x0D })
        {
            var raw = WeightFrame(0x04, 0x00, 80.0);
            raw[0] = kind;
            Assert.IsType<MeasurementFrame.Weight>(MeasurementParser.Parse(raw));
        }
    }

    /// <summary>An eight-electrode impedance frame: mask, kind 0, then up to four 32-bit slots.</summary>
    private static byte[] ImpedanceFrame(byte mask, params uint[] slots)
    {
        var payload = new List<byte> { mask, 0x00 };
        foreach (var slot in slots)
            payload.AddRange(VendorEncoding.UInt32Le(slot));
        return TorreCommands.Build(0x02, [.. payload]);
    }

    [Fact]
    public void An_arm_impedance_frame_fills_four_slots()
    {
        var frame = MeasurementParser.Parse(ImpedanceFrame(0x03, 1, 2, 3, 4));

        var impedances = Assert.IsType<MeasurementFrame.Impedances>(frame);
        Assert.Equal(4, impedances.Encoded.Count);
        Assert.Equal(1u, impedances.Encoded[ImpedanceSlot.RightArm20]);
        Assert.Equal(2u, impedances.Encoded[ImpedanceSlot.RightArm100]);
        Assert.Equal(3u, impedances.Encoded[ImpedanceSlot.LeftArm20]);
        Assert.Equal(4u, impedances.Encoded[ImpedanceSlot.LeftArm100]);
    }

    [Fact]
    public void A_trunk_and_right_leg_frame_reuses_the_same_slots()
    {
        var frame = MeasurementParser.Parse(ImpedanceFrame(0x0C, 10, 11, 12, 13));

        var impedances = Assert.IsType<MeasurementFrame.Impedances>(frame);
        Assert.Equal(10u, impedances.Encoded[ImpedanceSlot.Trunk20]);
        Assert.Equal(11u, impedances.Encoded[ImpedanceSlot.Trunk100]);
        Assert.Equal(12u, impedances.Encoded[ImpedanceSlot.RightLeg20]);
        Assert.Equal(13u, impedances.Encoded[ImpedanceSlot.RightLeg100]);
    }

    [Fact]
    public void A_left_leg_frame_carries_one_pair()
    {
        var frame = MeasurementParser.Parse(ImpedanceFrame(0x10, 20, 21));

        var impedances = Assert.IsType<MeasurementFrame.Impedances>(frame);
        Assert.Equal(2, impedances.Encoded.Count);
        Assert.Equal(20u, impedances.Encoded[ImpedanceSlot.LeftLeg20]);
        Assert.Equal(21u, impedances.Encoded[ImpedanceSlot.LeftLeg100]);
    }

    [Fact]
    public void Four_electrode_kinds_are_recognised_separately()
    {
        var single = TorreCommands.Build(0x02, VendorEncoding.Concat([0x00, 0x01], VendorEncoding.UInt32Le(777)));
        var dual = TorreCommands.Build(0x02, VendorEncoding.Concat(
            [0x00, 0x02], VendorEncoding.UInt32Le(777), VendorEncoding.UInt32Le(888)));

        var one = Assert.IsType<MeasurementFrame.FourElectrodeImpedance>(MeasurementParser.Parse(single));
        Assert.Equal(777u, one.Encoded20);
        Assert.Null(one.Encoded100);

        var two = Assert.IsType<MeasurementFrame.FourElectrodeImpedance>(MeasurementParser.Parse(dual));
        Assert.Equal(888u, two.Encoded100);
    }

    [Theory]
    [InlineData(0x80, ImpedanceErrorSegment.RightArm)]
    [InlineData(0x20, ImpedanceErrorSegment.RightArm)]
    [InlineData(0x40, ImpedanceErrorSegment.LeftArm)]
    [InlineData(0x10, ImpedanceErrorSegment.LeftArm)]
    [InlineData(0x08, ImpedanceErrorSegment.RightLeg)]
    [InlineData(0x04, ImpedanceErrorSegment.LeftLeg)]
    [InlineData(0x77, ImpedanceErrorSegment.Other)]
    public void Impedance_errors_name_the_segment(byte code, ImpedanceErrorSegment expected)
    {
        var frame = MeasurementParser.Parse(TorreCommands.Build(0x16, [0x01, 0x00, code]));

        var error = Assert.IsType<MeasurementFrame.ImpedanceError>(frame);
        Assert.Equal(expected, error.Segment);
        Assert.Equal(code, error.Code);
    }

    [Fact]
    public void Housekeeping_frames_are_recognised()
    {
        Assert.IsType<MeasurementFrame.HistoryAvailable>(
            MeasurementParser.Parse(TorreCommands.Build(0x05)));
        Assert.IsType<MeasurementFrame.UserSelecting>(
            MeasurementParser.Parse(TorreCommands.Build(0x06)));
    }

    [Fact]
    public void An_unmodelled_frame_is_surfaced_rather_than_thrown()
    {
        var frame = MeasurementParser.Parse(TorreCommands.Build(0x7F, [0x01, 0x02]));

        var unknown = Assert.IsType<MeasurementFrame.Unknown>(frame);
        Assert.Equal(0x7F, unknown.Kind);
    }

    [Fact]
    public void A_truncated_frame_does_not_throw()
    {
        Assert.IsType<MeasurementFrame.Unknown>(MeasurementParser.Parse([0x01, 0x02]));
        Assert.IsType<MeasurementFrame.Unknown>(MeasurementParser.Parse([]));
    }
}

public class MeasurementAccumulatorTests
{
    private static byte[] ImpedanceFrame(byte mask, params ushort[] deciOhms)
    {
        var payload = new List<byte> { mask, 0x00 };
        foreach (var z in deciOhms)
            payload.AddRange(VendorEncoding.UInt32Le(Impedance.EncodeDeciOhm(z)));
        return TorreCommands.Build(0x02, [.. payload]);
    }

    private static byte[] WeightFrame(byte stateA, byte stateB, double kg) =>
        TorreCommands.Build(0x01, VendorEncoding.Concat(
            [stateA, stateB], VendorEncoding.WeightCentikg(kg), new byte[10]));

    [Fact]
    public void Three_impedance_frames_and_a_completion_make_a_reading()
    {
        var accumulator = new MeasurementAccumulator();

        // Live, then settling.
        accumulator.Add(MeasurementParser.Parse(WeightFrame(0x00, 0x00, 94.8)));
        accumulator.Add(MeasurementParser.Parse(WeightFrame(0x04, 0x00, 95.0)));
        Assert.False(accumulator.HasFullImpedanceSet);

        accumulator.Add(MeasurementParser.Parse(ImpedanceFrame(0x03, 5200, 4600, 5150, 4550)));
        accumulator.Add(MeasurementParser.Parse(ImpedanceFrame(0x0C, 480, 420, 3000, 2650)));
        Assert.False(accumulator.HasFullImpedanceSet);

        accumulator.Add(MeasurementParser.Parse(ImpedanceFrame(0x10, 3020, 2660)));
        Assert.True(accumulator.HasFullImpedanceSet);

        // The scale says it is done.
        var reading = accumulator.Add(MeasurementParser.Parse(WeightFrame(0x24, 0x80, 95.0)));
        Assert.NotNull(reading);

        var set = reading.Impedances;
        Assert.NotNull(set);
        Assert.True(set.Value.IsPlausible());
        Assert.Equal(520.0, set.Value.RightArm20, 9);
        Assert.Equal(48.0, set.Value.Trunk20, 9);
        Assert.Equal(266.0, set.Value.LeftLeg100, 9);
        Assert.Equal(95.0, reading.WeightKg!.Value, 9);
        Assert.Equal(10, reading.Encoded.Count);
        Assert.True(reading.State.MeasurementComplete);
    }

    [Fact]
    public void Impedances_are_null_until_all_ten_arrive()
    {
        var accumulator = new MeasurementAccumulator();
        accumulator.Add(MeasurementParser.Parse(ImpedanceFrame(0x03, 5200, 4600, 5150, 4550)));
        Assert.Null(accumulator.Impedances());
    }

    [Fact]
    public void Reset_clears_everything()
    {
        var accumulator = new MeasurementAccumulator();
        accumulator.Add(MeasurementParser.Parse(ImpedanceFrame(0x10, 3020, 2660)));
        accumulator.Add(MeasurementParser.Parse(WeightFrame(0x04, 0x00, 95.0)));

        accumulator.Reset();

        Assert.Null(accumulator.LastWeightKg);
        Assert.Null(accumulator.LastState);
        Assert.Empty(accumulator.EncodedImpedances());
    }
}
