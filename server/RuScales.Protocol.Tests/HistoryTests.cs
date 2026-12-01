namespace RuScales.Protocol.Tests;

public class HistoryTests
{
    private static readonly DateTimeOffset Taken = DateTimeOffset.FromUnixTimeSeconds(1795590000);

    /// <summary>
    /// One stored record: time, weight, heart rate, kind, then ten encoded impedances as 20/100 kHz pairs.
    /// </summary>
    private static byte[] Record(
        DateTimeOffset takenAt,
        double kg,
        byte heartRate = 0,
        HistoryImpedanceKind kind = HistoryImpedanceKind.EightElectrode,
        int? footLengthMm = null)
    {
        ushort[] deciOhms = [5200, 4600, 5150, 4550, 480, 420, 3000, 2650, 3020, 2660];

        var impedances = new List<byte>();
        foreach (var z in deciOhms)
            impedances.AddRange(VendorEncoding.UInt32Le(Impedance.EncodeDeciOhm(z)));

        var record = VendorEncoding.Concat(
            VendorEncoding.UInt32Le(takenAt.ToUnixTimeSeconds()),
            VendorEncoding.WeightCentikg(kg),
            [heartRate, (byte)kind],
            [.. impedances]);

        return footLengthMm is { } foot
            ? VendorEncoding.Concat(record, VendorEncoding.UInt16Le(foot))
            : record;
    }

    private static byte[] Batch(string memberId, params byte[][] records) =>
        VendorEncoding.Concat([VendorEncoding.AsciiPadded(memberId, 64), .. records]);

    [Fact]
    public void A_record_is_48_bytes()
    {
        Assert.Equal(48, HistoryRecords.RecordLength);
        Assert.Equal(48, Record(Taken, 95.0).Length);
        Assert.Equal(50, Record(Taken, 95.0, footLengthMm: 268).Length);
    }

    [Fact]
    public void A_batch_yields_its_member_id_and_readings()
    {
        var batch = HistoryRecords.Parse(Batch("ryan-main", Record(Taken, 95.0), Record(Taken.AddDays(1), 94.6)));

        Assert.Equal("ryan-main", batch.MemberId);
        Assert.Equal(2, batch.Readings.Count);
        Assert.Equal(0, batch.SkippedImplausible);
        Assert.Equal(0, batch.TrailingBytes);

        Assert.Equal(95.0, batch.Readings[0].WeightKg, 9);
        Assert.Equal(Taken, batch.Readings[0].TakenAt);
        Assert.Equal(94.6, batch.Readings[1].WeightKg, 9);
    }

    [Fact]
    public void A_stored_reading_carries_all_ten_impedances()
    {
        // This is the point of the history path: a weigh-in with no phone present still comes back in full.
        var batch = HistoryRecords.Parse(Batch("ryan", Record(Taken, 95.0)));
        var reading = batch.Readings.Single();

        Assert.NotNull(reading.Encoded);
        Assert.Equal(10, reading.Encoded!.Length);

        var set = reading.Impedances;
        Assert.NotNull(set);
        Assert.True(set!.Value.IsPlausible());
        Assert.Equal(520.0, set.Value.RightArm20, 9);
        Assert.Equal(460.0, set.Value.RightArm100, 9);
        Assert.Equal(48.0, set.Value.Trunk20, 9);
        Assert.Equal(266.0, set.Value.LeftLeg100, 9);
    }

    [Fact]
    public void Heart_rate_of_zero_or_FF_reads_as_not_measured()
    {
        Assert.Null(HistoryRecords.ParseRecord(Record(Taken, 95.0, heartRate: 0x00))!.Value.HeartRate);
        Assert.Null(HistoryRecords.ParseRecord(Record(Taken, 95.0, heartRate: 0xFF))!.Value.HeartRate);
        Assert.Equal(58, HistoryRecords.ParseRecord(Record(Taken, 95.0, heartRate: 58))!.Value.HeartRate);
    }

    [Fact]
    public void Readings_from_before_the_sdks_cutoff_are_dropped()
    {
        // The SDK treats these as an unset clock rather than real data.
        var stale = Record(DateTimeOffset.FromUnixTimeSeconds(1_600_000_000), 80.0);
        var batch = HistoryRecords.Parse(Batch("ryan", stale, Record(Taken, 95.0)));

        Assert.Single(batch.Readings);
        Assert.Equal(1, batch.SkippedImplausible);
        Assert.Equal(95.0, batch.Readings[0].WeightKg, 9);
    }

    [Fact]
    public void ParseRecord_returns_null_for_an_implausible_timestamp()
    {
        Assert.Null(HistoryRecords.ParseRecord(Record(DateTimeOffset.UnixEpoch, 80.0)));
    }

    [Fact]
    public void Leftover_bytes_are_reported_rather_than_ignored()
    {
        // A non-zero count means our record length is wrong for this device, which the first capture
        // should fail loudly on.
        var batch = HistoryRecords.Parse(Batch("ryan", Record(Taken, 95.0), [0x01, 0x02, 0x03]));

        Assert.Single(batch.Readings);
        Assert.Equal(3, batch.TrailingBytes);
    }

    [Fact]
    public void Foot_length_records_are_50_bytes_and_parse_the_extra_field()
    {
        var batch = HistoryRecords.Parse(
            Batch("ryan", Record(Taken, 95.0, footLengthMm: 268)), includesFootLength: true);

        var reading = batch.Readings.Single();
        Assert.Equal(268, reading.FootLengthMm);
        Assert.Equal(0, batch.TrailingBytes);
    }

    [Fact]
    public void Four_electrode_records_carry_no_eight_electrode_set()
    {
        var reading = HistoryRecords
            .ParseRecord(Record(Taken, 95.0, kind: HistoryImpedanceKind.FourElectrode))!.Value;

        Assert.Equal(HistoryImpedanceKind.FourElectrode, reading.Kind);
        Assert.Null(reading.Encoded);
        Assert.Null(reading.Impedances);
    }

    [Fact]
    public void An_empty_batch_has_no_readings()
    {
        var batch = HistoryRecords.Parse(Batch("ryan"));

        Assert.Equal("ryan", batch.MemberId);
        Assert.Empty(batch.Readings);
    }

    [Fact]
    public void A_payload_shorter_than_the_member_id_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => HistoryRecords.Parse(new byte[10]));
    }

    [Fact]
    public void A_short_record_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => HistoryRecords.ParseRecord(new byte[20]));
    }

    [Fact]
    public void History_arrives_as_chunked_data_and_reassembles()
    {
        // End to end: what the scale sends on FFF2, reassembled and parsed.
        var payload = Batch("ryan", Record(Taken, 95.0), Record(Taken.AddDays(1), 94.6));
        var chunks = VendorEncoding.Chunk(payload, VendorEncoding.FallbackMtu);

        var batch = HistoryRecords.Parse(VendorEncoding.Reassemble(chunks, dropRepeatedIndexes: true));

        Assert.Equal(2, batch.Readings.Count);
        Assert.Equal(0, batch.TrailingBytes);
    }
}
