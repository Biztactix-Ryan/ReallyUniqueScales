// Readings the scale stored while nothing was connected (docs/protocol.md §3.2, "History stored on the
// scale"). Ported from m97.J / m97.E.
//
// This is why the app does not have to be running when someone weighs in: the scale keeps the full ten
// impedances per reading and hands them over later.

namespace RuScales.Protocol;

/// <summary>What kind of electrode set produced a stored reading.</summary>
public enum HistoryImpedanceKind
{
    EightElectrode = 0x00,
    FourElectrode = 0x01,
    FourElectrodeDualFrequency = 0x02,
}

/// <param name="TakenAt">When the scale recorded it, from its own clock — so keep the clock synced.</param>
/// <param name="WeightKg">Weight in kg.</param>
/// <param name="HeartRate">Null when not measured.</param>
/// <param name="Kind">Which electrode set produced it.</param>
/// <param name="Encoded">The ten encoded impedance words, in frame order, when <see cref="Kind"/> is eight-electrode.</param>
/// <param name="Impedances">The decoded set, when eight-electrode.</param>
/// <param name="FootLengthMm">Only on devices that measure it.</param>
public readonly record struct HistoryReading(
    DateTimeOffset TakenAt,
    double WeightKg,
    int? HeartRate,
    HistoryImpedanceKind Kind,
    uint[]? Encoded,
    ImpedanceSet? Impedances,
    int? FootLengthMm);

public static class HistoryRecords
{
    /// <summary>Record length for the eight-electrode form.</summary>
    public const int RecordLength = 48;

    /// <summary>Record length on devices that also report foot length.</summary>
    public const int RecordLengthWithFootLength = 50;

    /// <summary>
    /// The SDK discards readings older than this (<c>rva.u</c>, 2023-02-02), treating them as an unset
    /// clock rather than real data. We keep the same rule so a scale with a flat battery cannot inject
    /// 1970 timestamps.
    /// </summary>
    public static readonly DateTimeOffset EarliestPlausible = DateTimeOffset.FromUnixTimeMilliseconds(1675353600000);

    /// <summary>
    /// Splits a reassembled history payload: a 64-byte member id, then fixed-length records.
    /// </summary>
    /// <param name="payload">The bytes collected from the <c>00 &lt;index&gt;</c> data frames.</param>
    /// <param name="includesFootLength">
    /// True for devices whose config reports foot-length support, which makes records 50 bytes instead of
    /// 48. The CF577's catalogue entry does not, so the default is false.
    /// </param>
    public static HistoryBatch Parse(ReadOnlySpan<byte> payload, bool includesFootLength = false)
    {
        if (payload.Length < VendorEncoding.IdLength)
            throw new ArgumentException("history payload is shorter than its member id", nameof(payload));

        var memberId = System.Text.Encoding.UTF8
            .GetString(payload[..VendorEncoding.IdLength])
            .TrimEnd('\0');

        var recordLength = includesFootLength ? RecordLengthWithFootLength : RecordLength;
        var body = payload[VendorEncoding.IdLength..];
        var count = body.Length / recordLength;

        var readings = new List<HistoryReading>(count);
        var skipped = 0;
        for (var i = 0; i < count; i++)
        {
            var record = body.Slice(i * recordLength, recordLength);
            var reading = ParseRecord(record, includesFootLength);
            if (reading is null)
            {
                skipped++;
                continue;
            }

            readings.Add(reading.Value);
        }

        return new HistoryBatch(memberId, readings, skipped, body.Length % recordLength);
    }

    /// <summary>Parses one record, or null if its timestamp is implausible.</summary>
    public static HistoryReading? ParseRecord(ReadOnlySpan<byte> record, bool includesFootLength = false)
    {
        var minimum = includesFootLength ? RecordLengthWithFootLength : RecordLength;
        if (record.Length < minimum)
            throw new ArgumentException($"history record shorter than {minimum} bytes", nameof(record));

        var takenAt = DateTimeOffset.FromUnixTimeSeconds(VendorEncoding.ReadUInt32Le(record, 0));
        if (takenAt < EarliestPlausible)
            return null;

        var weightKg = VendorEncoding.ReadUInt16Le(record, 4) / 100.0;
        int? heartRate = record[6] is 0x00 or 0xFF ? null : record[6];
        var kind = (HistoryImpedanceKind)record[7];

        uint[]? encoded = null;
        ImpedanceSet? impedances = null;
        if (kind == HistoryImpedanceKind.EightElectrode)
        {
            encoded = new uint[10];
            for (var i = 0; i < 10; i++)
                encoded[i] = VendorEncoding.ReadUInt32Le(record, 8 + i * 4);
            impedances = Impedance.DecodePairs(encoded);
        }

        int? footLength = includesFootLength ? VendorEncoding.ReadUInt16Le(record, 48) : null;

        return new HistoryReading(takenAt, weightKg, heartRate, kind, encoded, impedances, footLength);
    }
}

/// <param name="MemberId">The member id the batch belongs to.</param>
/// <param name="Readings">The readings that passed the plausibility check.</param>
/// <param name="SkippedImplausible">How many were dropped for an impossible timestamp.</param>
/// <param name="TrailingBytes">
/// Leftover bytes that did not form a whole record. Non-zero means our record length is wrong for this
/// device — worth failing loudly on during the first capture.
/// </param>
public readonly record struct HistoryBatch(
    string MemberId,
    IReadOnlyList<HistoryReading> Readings,
    int SkippedImplausible,
    int TrailingBytes);
