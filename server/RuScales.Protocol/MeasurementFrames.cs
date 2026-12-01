// The measurement stream on FFF3 (docs/protocol.md §3.2, "Measurement stream on FFF3").
//
// Ported from m97.Y / m97.L / rq9.D in the decompiled SDK. These are the frames that carry a reading:
// weight and state as you stand there, then the impedances in three frames, then a frame whose state says
// the measurement is complete.

namespace RuScales.Protocol;

public enum WeightState
{
    /// <summary>Weight is still moving.</summary>
    Live,

    /// <summary>Settled. The reading the scale will keep.</summary>
    Stable,

    /// <summary>Over capacity.</summary>
    Overweight,

    /// <summary>Nobody on the scale.</summary>
    Off,
}

public enum ImpedanceState
{
    NotMeasured,
    Measuring,
    Succeeded,
    Failed,
}

public enum HeartRateState
{
    NotMeasured,
    Measuring,
    Succeeded,
    Failed,
}

public enum FootLengthState
{
    NotMeasured,
    Preparing,
    Measuring,
    Succeeded,
    Failed,
}

public enum EcgState
{
    NotMeasured,
    Measuring,
    Succeeded,
    Failed,
}

/// <summary>The two state bytes of a weight frame, decoded.</summary>
public readonly record struct ScaleState(
    bool ZeroCaptured,
    bool CalibrationMode,
    WeightState Weight,
    ImpedanceState Impedance,
    HeartRateState HeartRate,
    FootLengthState FootLength,
    EcgState Ecg,
    bool PoweringOff,
    bool MeasurementComplete,
    byte RawA,
    byte RawB)
{
    public static ScaleState Decode(byte a, byte b) => new(
        ZeroCaptured: (a & 0x01) == 0x01,
        CalibrationMode: (a & 0x02) == 0x02,
        Weight: (a & 0x0C) switch
        {
            0x0C => WeightState.Off,
            0x08 => WeightState.Overweight,
            0x04 => WeightState.Stable,
            _ => WeightState.Live,
        },
        Impedance: (a & 0x30) switch
        {
            0x30 => ImpedanceState.Failed,
            0x20 => ImpedanceState.Succeeded,
            0x10 => ImpedanceState.Measuring,
            _ => ImpedanceState.NotMeasured,
        },
        HeartRate: (a & 0xC0) switch
        {
            0xC0 => HeartRateState.Failed,
            0x80 => HeartRateState.Succeeded,
            0x40 => HeartRateState.Measuring,
            _ => HeartRateState.NotMeasured,
        },
        FootLength: (b & 0x1C) switch
        {
            // Tested in the SDK's order: 0x0C before 0x04 and 0x08, because they overlap.
            var f when (f & 0x0C) == 0x0C => FootLengthState.Succeeded,
            var f when (f & 0x04) == 0x04 => FootLengthState.Preparing,
            var f when (f & 0x08) == 0x08 => FootLengthState.Measuring,
            var f when (f & 0x10) == 0x10 => FootLengthState.Failed,
            _ => FootLengthState.NotMeasured,
        },
        Ecg: (b & 0x03) switch
        {
            3 => EcgState.Failed,
            2 => EcgState.Succeeded,
            1 => EcgState.Measuring,
            _ => EcgState.NotMeasured,
        },
        PoweringOff: (b & 0x40) == 0x40,
        MeasurementComplete: (b & 0x80) == 0x80,
        RawA: a,
        RawB: b);
}

/// <summary>Which segment the scale could not measure (<c>ImpedanceErrorType</c>).</summary>
public enum ImpedanceErrorSegment
{
    Other,
    RightArm,
    LeftArm,
    RightLeg,
    LeftLeg,
}

public abstract record MeasurementFrame
{
    /// <summary>Weight, state and the optional extras (frame <c>01</c>, <c>11</c>, <c>19</c>, <c>0D</c>).</summary>
    /// <param name="WeightKg">
    /// Weight in kg. On the wire it is 0.01 kg: the SDK stores the raw u16 and its own getter
    /// (<c>com.lefu.ppbase.a.k()</c>) divides by 100.
    /// </param>
    /// <param name="HeartRate">Only set when the state says the heart-rate measurement succeeded.</param>
    /// <param name="PlainImpedanceOhms">Only set for direct-current four-electrode models.</param>
    public sealed record Weight(
        double WeightKg,
        ScaleState State,
        TorreCommands.DisplayUnit DisplayUnit,
        int? HeartRate,
        int? FootLengthMm,
        int? SpO2,
        double? PlainImpedanceOhms) : MeasurementFrame;

    /// <summary>
    /// Part of an impedance set (frame <c>02</c>). The ten values arrive across three of these, each
    /// carrying up to two 20/100 kHz pairs, selected by a bitmask.
    /// </summary>
    public sealed record Impedances(IReadOnlyDictionary<ImpedanceSlot, uint> Encoded) : MeasurementFrame;

    /// <summary>A four-electrode reading (frame <c>02</c> with kind 1 or 2); not this model.</summary>
    public sealed record FourElectrodeImpedance(uint Encoded20, uint? Encoded100) : MeasurementFrame;

    /// <summary>The scale could not measure a segment (frame <c>16</c>).</summary>
    public sealed record ImpedanceError(ImpedanceErrorSegment Segment, byte Code) : MeasurementFrame;

    /// <summary>The scale has stored readings we have not fetched (frame <c>05</c>).</summary>
    public sealed record HistoryAvailable : MeasurementFrame;

    /// <summary>A user is being chosen on the scale itself (frame <c>06</c>).</summary>
    public sealed record UserSelecting : MeasurementFrame;

    /// <summary>Anything we do not model, kept so callers can log it.</summary>
    public sealed record Unknown(byte Kind, byte[] Raw) : MeasurementFrame;
}

/// <summary>One of the ten impedance values, identified by segment and frequency.</summary>
public enum ImpedanceSlot
{
    RightArm20,
    RightArm100,
    LeftArm20,
    LeftArm100,
    Trunk20,
    Trunk100,
    RightLeg20,
    RightLeg100,
    LeftLeg20,
    LeftLeg100,
}

public static class MeasurementParser
{
    /// <summary>Parses one notification from <see cref="TorreGatt.Measurement"/>.</summary>
    /// <param name="frame">The notification's bytes.</param>
    /// <param name="directCurrentModel">
    /// True for four-electrode direct-current models (<c>PPDeviceCalcuteTypeDirect</c>), the only ones
    /// whose weight frames carry a plain impedance. The CF577 is not one.
    /// </param>
    public static MeasurementFrame Parse(ReadOnlySpan<byte> frame, bool directCurrentModel = false)
    {
        if (frame.Length < 2)
            return new MeasurementFrame.Unknown(frame.IsEmpty ? (byte)0 : frame[0], frame.ToArray());

        return frame[0] switch
        {
            0x01 or 0x11 or 0x19 or 0x0D => ParseWeight(frame, directCurrentModel),
            0x02 => ParseImpedance(frame),
            0x16 => ParseImpedanceError(frame),
            0x05 => new MeasurementFrame.HistoryAvailable(),
            0x06 => new MeasurementFrame.UserSelecting(),
            _ => new MeasurementFrame.Unknown(frame[0], frame.ToArray()),
        };
    }

    private static MeasurementFrame ParseWeight(ReadOnlySpan<byte> frame, bool directCurrentModel)
    {
        if (frame.Length < 8)
            return new MeasurementFrame.Unknown(frame[0], frame.ToArray());

        var state = ScaleState.Decode(frame[2], frame[3]);
        var weightKg = VendorEncoding.ReadUInt16Le(frame, 4) / 100.0;
        var unit = (TorreCommands.DisplayUnit)frame[6];

        // The SDK reads this byte only while state A says the heart-rate measurement succeeded (m97.L);
        // in any other state it is not a heart rate. 0x00 and 0xFF both mean "none" (rq9.b).
        int? heartRate = state.HeartRate == HeartRateState.Succeeded && frame[7] is not (0x00 or 0xFF)
            ? frame[7]
            : null;

        int? footLength = null;
        if (frame.Length >= 17 && state.FootLength is FootLengthState.Succeeded or FootLengthState.Measuring)
            footLength = VendorEncoding.ReadUInt16Le(frame, 15);

        // Only frame 0x19 carries SpO2, in the byte the other frames use for light level.
        int? spO2 = null;
        if (frame[0] == 0x19 && frame.Length >= 16)
            spO2 = frame[15] is 0x00 or 0xFF ? null : frame[15];

        // Four-electrode DC models report a plain, unencoded impedance here. The SDK reads it for those
        // models only, and not from the frame that reports completion (m97.L); on any other model these
        // bytes are not an impedance.
        double? plainImpedance = null;
        if (directCurrentModel && !state.MeasurementComplete && frame.Length >= 14)
        {
            var raw = VendorEncoding.ReadUInt16Le(frame, 10);
            if (raw != 0)
                plainImpedance = raw / 10.0;
        }

        return new MeasurementFrame.Weight(weightKg, state, unit, heartRate, footLength, spO2, plainImpedance);
    }

    private static MeasurementFrame ParseImpedance(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 8)
            return new MeasurementFrame.Unknown(frame[0], frame.ToArray());

        var mask = frame[2];
        var kind = frame[3];

        if (kind == 0x01)
            return new MeasurementFrame.FourElectrodeImpedance(VendorEncoding.ReadUInt32Le(frame, 4), null);

        if (kind == 0x02)
        {
            if (frame.Length < 12)
                return new MeasurementFrame.Unknown(frame[0], frame.ToArray());
            return new MeasurementFrame.FourElectrodeImpedance(
                VendorEncoding.ReadUInt32Le(frame, 4),
                VendorEncoding.ReadUInt32Le(frame, 8));
        }

        // Eight-electrode: up to two 20/100 kHz pairs per frame, in four fixed slots from byte 4, with the
        // mask saying which segments they belong to.
        var values = new Dictionary<ImpedanceSlot, uint>();

        if ((mask & 0x01) == 0x01)
            ReadPair(frame, values, 0, ImpedanceSlot.RightArm20, ImpedanceSlot.RightArm100);
        if ((mask & 0x02) == 0x02)
            ReadPair(frame, values, 2, ImpedanceSlot.LeftArm20, ImpedanceSlot.LeftArm100);
        if ((mask & 0x04) == 0x04)
            ReadPair(frame, values, 0, ImpedanceSlot.Trunk20, ImpedanceSlot.Trunk100);
        if ((mask & 0x08) == 0x08)
            ReadPair(frame, values, 2, ImpedanceSlot.RightLeg20, ImpedanceSlot.RightLeg100);
        if ((mask & 0x10) == 0x10)
            ReadPair(frame, values, 0, ImpedanceSlot.LeftLeg20, ImpedanceSlot.LeftLeg100);

        return new MeasurementFrame.Impedances(values);
    }

    /// <summary>
    /// Reads one 20/100 kHz pair from a fixed slot. Slots are four bytes each from offset 4, and a frame
    /// carries at most two pairs; which segments they belong to comes from the mask.
    /// </summary>
    private static void ReadPair(ReadOnlySpan<byte> frame, Dictionary<ImpedanceSlot, uint> values,
        int slotIndex, ImpedanceSlot at20, ImpedanceSlot at100)
    {
        var offset = 4 + slotIndex * 4;
        if (frame.Length < offset + 8)
            return;

        values[at20] = VendorEncoding.ReadUInt32Le(frame, offset);
        values[at100] = VendorEncoding.ReadUInt32Le(frame, offset + 4);
    }

    private static MeasurementFrame ParseImpedanceError(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 5)
            return new MeasurementFrame.Unknown(frame[0], frame.ToArray());

        var code = frame[4];
        var segment = code switch
        {
            0x80 or 0x20 => ImpedanceErrorSegment.RightArm,
            0x40 or 0x10 => ImpedanceErrorSegment.LeftArm,
            0x08 or 0x02 => ImpedanceErrorSegment.RightLeg,
            0x04 or 0x01 => ImpedanceErrorSegment.LeftLeg,
            _ => ImpedanceErrorSegment.Other,
        };

        return new MeasurementFrame.ImpedanceError(segment, code);
    }
}

/// <summary>A finished measurement, as handed over when the scale reports completion.</summary>
/// <param name="WeightKg">The last weight seen, or null if no weight frame carried one.</param>
/// <param name="State">The state bytes of the completing frame.</param>
/// <param name="HeartRate">Null when not measured.</param>
/// <param name="Encoded">The raw encoded impedance words that arrived, which are what we store.</param>
/// <param name="Impedances">The decoded set, or null unless all ten arrived (a weight-only reading).</param>
public sealed record CompletedReading(
    double? WeightKg,
    ScaleState State,
    int? HeartRate,
    IReadOnlyDictionary<ImpedanceSlot, uint> Encoded,
    ImpedanceSet? Impedances);

/// <summary>
/// Collects the three impedance frames and the weight frames of one measurement and hands back the
/// reading when the scale says it is complete, mirroring what the SDK does in <c>m97.L</c>: it passes the
/// accumulated model on, clears it, and ignores further completion frames for two seconds, because the
/// scale repeats that frame.
/// </summary>
public sealed class MeasurementAccumulator
{
    /// <summary>How long after a completion the SDK treats further completion frames as repeats.</summary>
    public static readonly TimeSpan RepeatWindow = TimeSpan.FromSeconds(2);

    private readonly Dictionary<ImpedanceSlot, uint> _encoded = new();
    private readonly TimeProvider _time;
    private long? _lastCompletion;

    /// <param name="time">Clock for the repeat window; injectable so tests are deterministic.</param>
    public MeasurementAccumulator(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    public double? LastWeightKg { get; private set; }

    public ScaleState? LastState { get; private set; }

    public int? HeartRate { get; private set; }

    /// <summary>True once all ten impedances have arrived.</summary>
    public bool HasFullImpedanceSet => _encoded.Count == 10;

    /// <summary>
    /// Feeds one parsed frame. Returns the finished reading when this frame completes a measurement, and
    /// null otherwise. Returning a reading also clears the accumulator, so impedances from one measurement
    /// can never attach to the next.
    /// </summary>
    public CompletedReading? Add(MeasurementFrame frame)
    {
        switch (frame)
        {
            case MeasurementFrame.Weight weight:
                if (weight.State.MeasurementComplete && IsRepeatCompletion())
                    return null;

                // The SDK does not take the weight from an over-capacity frame.
                if (weight.State.Weight != WeightState.Overweight)
                    LastWeightKg = weight.WeightKg;
                LastState = weight.State;
                HeartRate = weight.HeartRate ?? HeartRate;

                if (!weight.State.MeasurementComplete)
                    return null;

                var reading = new CompletedReading(
                    LastWeightKg,
                    weight.State,
                    HeartRate,
                    new Dictionary<ImpedanceSlot, uint>(_encoded),
                    Impedances());
                _lastCompletion = _time.GetTimestamp();
                Reset();
                return reading;

            case MeasurementFrame.Impedances impedances:
                foreach (var (slot, value) in impedances.Encoded)
                    _encoded[slot] = value;
                return null;

            default:
                return null;
        }
    }

    private bool IsRepeatCompletion() =>
        _lastCompletion is { } last && _time.GetElapsedTime(last) <= RepeatWindow;

    /// <summary>The decoded impedances so far, or null until all ten have arrived.</summary>
    public ImpedanceSet? Impedances()
    {
        if (!HasFullImpedanceSet)
            return null;

        return new ImpedanceSet(
            RightArm20: Impedance.DecodeOhms(_encoded[ImpedanceSlot.RightArm20]),
            LeftArm20: Impedance.DecodeOhms(_encoded[ImpedanceSlot.LeftArm20]),
            Trunk20: Impedance.DecodeOhms(_encoded[ImpedanceSlot.Trunk20]),
            RightLeg20: Impedance.DecodeOhms(_encoded[ImpedanceSlot.RightLeg20]),
            LeftLeg20: Impedance.DecodeOhms(_encoded[ImpedanceSlot.LeftLeg20]),
            RightArm100: Impedance.DecodeOhms(_encoded[ImpedanceSlot.RightArm100]),
            LeftArm100: Impedance.DecodeOhms(_encoded[ImpedanceSlot.LeftArm100]),
            Trunk100: Impedance.DecodeOhms(_encoded[ImpedanceSlot.Trunk100]),
            RightLeg100: Impedance.DecodeOhms(_encoded[ImpedanceSlot.RightLeg100]),
            LeftLeg100: Impedance.DecodeOhms(_encoded[ImpedanceSlot.LeftLeg100]));
    }

    /// <summary>The raw encoded words collected so far.</summary>
    public IReadOnlyDictionary<ImpedanceSlot, uint> EncodedImpedances() => _encoded;

    /// <summary>
    /// Discards everything collected. The repeat window is kept, so a completion frame the scale is still
    /// repeating does not count as a new measurement.
    /// </summary>
    public void Reset()
    {
        _encoded.Clear();
        LastWeightKg = null;
        LastState = null;
        HeartRate = null;
    }
}
