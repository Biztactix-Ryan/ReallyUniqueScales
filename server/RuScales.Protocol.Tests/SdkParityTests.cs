// Behaviour checked against the decompiled SDK source itself (m97.L / m97.h / m97.Q / m97.W, rq9.a,
// rq9.m, np9), not against docs/protocol.md. Each test names the vendor method it mirrors.

using Xunit;

namespace RuScales.Protocol.Tests;

public class SdkParityTests
{
    private sealed class ManualTime : TimeProvider
    {
        private long _ticks = 1_000_000;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    private static byte[] WeightFrame(byte stateA, byte stateB, double kg, byte heartRate = 0,
        ushort plainImpedance = 0) =>
        TorreCommands.Build(0x01, VendorEncoding.Concat(
            [stateA, stateB],
            VendorEncoding.WeightCentikg(kg),
            [0x00, heartRate, 0x00, 0x00],
            VendorEncoding.UInt16Le(plainImpedance),
            new byte[4]));

    private static byte[] ImpedanceFrame(byte mask, params ushort[] deciOhms)
    {
        var payload = new List<byte> { mask, 0x00 };
        foreach (var z in deciOhms)
            payload.AddRange(VendorEncoding.UInt32Le(Impedance.EncodeDeciOhm(z)));
        return TorreCommands.Build(0x02, [.. payload]);
    }

    private static MeasurementFrame.Weight Weight(byte[] frame, bool directCurrent = false) =>
        Assert.IsType<MeasurementFrame.Weight>(MeasurementParser.Parse(frame, directCurrent));

    private static void FeedFullImpedances(MeasurementAccumulator accumulator)
    {
        accumulator.Add(MeasurementParser.Parse(ImpedanceFrame(0x03, 5200, 4600, 5150, 4550)));
        accumulator.Add(MeasurementParser.Parse(ImpedanceFrame(0x0C, 480, 420, 3000, 2650)));
        accumulator.Add(MeasurementParser.Parse(ImpedanceFrame(0x10, 3020, 2660)));
    }

    // ---- m97.L: byte 7 is a heart rate only while state A says "heart rate success" (0x80).

    [Theory]
    [InlineData(0x04)] // not measured
    [InlineData(0x44)] // measuring
    [InlineData(0xC4)] // failed
    public void Heart_rate_byte_is_ignored_unless_the_state_says_success(byte stateA)
    {
        Assert.Null(Weight(WeightFrame(stateA, 0x00, 95.0, heartRate: 62)).HeartRate);
    }

    [Fact]
    public void Heart_rate_is_read_when_the_state_says_success()
    {
        Assert.Equal(62, Weight(WeightFrame(0x84, 0x00, 95.0, heartRate: 62)).HeartRate);
    }

    // ---- m97.L: plain impedance only for PPDeviceCalcuteTypeDirect, and not on the completing frame.

    [Fact]
    public void Plain_impedance_is_only_read_for_direct_current_models()
    {
        var frame = WeightFrame(0x04, 0x00, 95.0, plainImpedance: 5123);

        Assert.Null(Weight(frame).PlainImpedanceOhms);
        Assert.Equal(512.3, Weight(frame, directCurrent: true).PlainImpedanceOhms!.Value, 9);
        Assert.Null(Weight(WeightFrame(0x04, 0x80, 95.0, plainImpedance: 5123), directCurrent: true)
            .PlainImpedanceOhms);
    }

    // ---- m97.L: on completion the model is handed on and cleared (aVar.Q()); completion frames within
    //      2000 ms of the last one are dropped as repeats.

    [Fact]
    public void A_completion_hands_back_the_reading_and_clears_the_accumulator()
    {
        var accumulator = new MeasurementAccumulator(new ManualTime());
        accumulator.Add(MeasurementParser.Parse(WeightFrame(0x04, 0x00, 95.0)));
        FeedFullImpedances(accumulator);

        var reading = accumulator.Add(MeasurementParser.Parse(WeightFrame(0x24, 0x80, 95.0)));

        Assert.NotNull(reading);
        Assert.NotNull(reading.Impedances);
        Assert.False(accumulator.HasFullImpedanceSet);
        Assert.Null(accumulator.LastWeightKg);
        Assert.Empty(accumulator.EncodedImpedances());
    }

    [Fact]
    public void Repeated_completion_frames_within_two_seconds_are_ignored()
    {
        var time = new ManualTime();
        var accumulator = new MeasurementAccumulator(time);
        FeedFullImpedances(accumulator);
        Assert.NotNull(accumulator.Add(MeasurementParser.Parse(WeightFrame(0x24, 0x80, 95.0))));

        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Null(accumulator.Add(MeasurementParser.Parse(WeightFrame(0x24, 0x80, 95.0))));
        time.Advance(TimeSpan.FromMilliseconds(1500)); // exactly 2000 ms: still a repeat (<=)
        Assert.Null(accumulator.Add(MeasurementParser.Parse(WeightFrame(0x24, 0x80, 95.0))));
        Assert.Null(accumulator.LastWeightKg);
    }

    [Fact]
    public void A_later_weight_only_measurement_does_not_inherit_old_impedances()
    {
        var time = new ManualTime();
        var accumulator = new MeasurementAccumulator(time);
        FeedFullImpedances(accumulator);
        Assert.NotNull(accumulator.Add(MeasurementParser.Parse(WeightFrame(0x24, 0x80, 95.0))));

        time.Advance(TimeSpan.FromSeconds(30));
        accumulator.Add(MeasurementParser.Parse(WeightFrame(0x04, 0x00, 71.2)));
        var second = accumulator.Add(MeasurementParser.Parse(WeightFrame(0x34, 0x80, 71.2)));

        Assert.NotNull(second);
        Assert.Equal(71.2, second.WeightKg!.Value, 9);
        Assert.Null(second.Impedances);
        Assert.Empty(second.Encoded);
    }

    [Fact]
    public void An_overweight_frame_does_not_replace_the_weight()
    {
        var accumulator = new MeasurementAccumulator(new ManualTime());
        accumulator.Add(MeasurementParser.Parse(WeightFrame(0x04, 0x00, 95.0)));
        accumulator.Add(MeasurementParser.Parse(WeightFrame(0x08, 0x00, 655.35)));

        Assert.Equal(95.0, accumulator.LastWeightKg!.Value, 9);
    }

    [Fact]
    public void The_latest_successful_heart_rate_is_the_one_kept()
    {
        var accumulator = new MeasurementAccumulator(new ManualTime());
        accumulator.Add(MeasurementParser.Parse(WeightFrame(0x44, 0x00, 95.0, heartRate: 200)));
        accumulator.Add(MeasurementParser.Parse(WeightFrame(0x84, 0x00, 95.0, heartRate: 61)));
        accumulator.Add(MeasurementParser.Parse(WeightFrame(0x84, 0x00, 95.0, heartRate: 63)));

        var reading = accumulator.Add(MeasurementParser.Parse(WeightFrame(0x84, 0x80, 95.0, heartRate: 63)));
        Assert.Equal(63, reading!.HeartRate);
    }

    // ---- m97.W: these control replies carry their result in byte 2, with no sub-command.

    [Theory]
    [InlineData("040100")] // sync time
    [InlineData("090100")] // factory reset
    [InlineData("100100")] // keep-alive
    [InlineData("160100")] // delete all users
    [InlineData("240100")] // start measure
    [InlineData("390100")] // RGB
    public void Result_only_control_replies_succeed_on_a_zero_in_byte_2(string hex)
    {
        var reply = TorreReply.Parse(VendorEncoding.FromHex(hex), TorreChannel.Control);

        Assert.True(reply.IsResultOnly);
        Assert.Null(reply.Sub);
        Assert.True(reply.Succeeded);
    }

    [Fact]
    public void Result_only_control_replies_fail_on_a_non_zero_byte_2()
    {
        Assert.False(TorreReply.Parse(VendorEncoding.FromHex("040101"), TorreChannel.Control).Succeeded);
    }

    [Fact]
    public void The_same_command_byte_on_the_data_characteristic_keeps_its_sub_command()
    {
        // 04 on FFF2 is the WiFi network list (m97.V), not the sync-time reply.
        var reply = TorreReply.Parse(VendorEncoding.FromHex("04020200"), TorreChannel.Data);

        Assert.False(reply.IsResultOnly);
        Assert.Equal<byte?>(0x02, reply.Sub);
        Assert.Equal<byte?>(0x00, reply.Result);
    }

    // ---- m97.W case "02": needs length byte 02; a value <= 0 becomes 20.

    [Fact]
    public void An_mtu_reply_of_zero_falls_back_to_twenty()
    {
        var reply = TorreReply.Parse(VendorEncoding.FromHex("02020000"), TorreChannel.Control);
        Assert.Equal(20, TorreReplyInterpreter.ReadMtu(reply));
    }

    [Fact]
    public void A_history_reply_on_the_data_characteristic_is_not_an_mtu()
    {
        var history = TorreReply.Parse(VendorEncoding.FromHex("02020800"), TorreChannel.Data);
        Assert.Null(TorreReplyInterpreter.ReadMtu(history));

        var wrongLength = TorreReply.Parse(VendorEncoding.FromHex("020300F400"), TorreChannel.Control);
        Assert.Null(TorreReplyInterpreter.ReadMtu(wrongLength));
    }

    [Fact]
    public void Data_characteristic_interpreters_ignore_control_replies()
    {
        var control = TorreReply.Parse(VendorEncoding.FromHex("02020A00"), TorreChannel.Control);
        Assert.Null(TorreReplyInterpreter.ReadHistoryBatchStatus(control));
    }

    // ---- m97.h, state rq9.n: a history chunk whose index was already seen is dropped.

    [Fact]
    public void A_repeated_history_chunk_is_dropped()
    {
        var payload = new byte[64 + 48 * 3];
        Random.Shared.NextBytes(payload);
        var chunks = VendorEncoding.Chunk(payload, VendorEncoding.FallbackMtu);
        var withRepeat = chunks.Take(3).Append(chunks[2]).Concat(chunks.Skip(3)).ToList();

        Assert.Equal(payload, VendorEncoding.Reassemble(withRepeat, dropRepeatedIndexes: true));
        Assert.NotEqual(payload.Length, VendorEncoding.Reassemble(withRepeat).Length);
    }

    // ---- rq9.a / np9.g: an empty user id in the delete path is DE then zeros.

    [Fact]
    public void Delete_identity_with_no_user_id_starts_with_DE()
    {
        var identity = UserRecord.BuildDeleteIdentity("");

        Assert.Equal(128, identity.Length);
        Assert.Equal(0xDE, identity[0]);
        Assert.All(identity.Skip(1).Take(63), b => Assert.Equal(0x00, b));
        Assert.All(identity.Skip(64), b => Assert.Equal(0xFF, b));
    }

    // ---- mp9.b3: the history fetch sends the 64-byte user id alone; np9.h is 64 ASCII '0'.

    [Fact]
    public void History_user_id_is_64_bytes()
    {
        Assert.Equal(64, UserRecord.BuildHistoryUserId("ryan").Length);
        Assert.All(UserRecord.BuildHistoryUserId(TorreCommands.TouristUserId), b => Assert.Equal(0x30, b));
    }

    // ---- rq9.m: the birthday field exists only when the device config asks, and is 00000000 if unset.

    [Fact]
    public void Birthday_field_follows_the_device_not_the_profile()
    {
        var withBirthday = new UserProfile
        {
            UserId = "ryan", AgeYears = 41, Sex = Sex.Male, HeightCm = 185,
            Birthday = new DateOnly(1985, 3, 14),
        };
        var without = new UserProfile { UserId = "ryan", AgeYears = 41, Sex = Sex.Male, HeightCm = 185 };

        Assert.Equal(983, UserRecord.BuildFull(withBirthday).Length);

        var zeros = UserRecord.BuildFull(without, includeBirthday: true);
        Assert.Equal(987, zeros.Length);
        Assert.Equal("00000000", VendorEncoding.ToHex(zeros.AsSpan(983, 4)));
    }
}
