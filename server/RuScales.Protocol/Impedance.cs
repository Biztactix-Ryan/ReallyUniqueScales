// Lefu's impedance encoding (docs/protocol.md §5.1), ported from Bh22DecodeImpedance in
// libbh2BodyComposition.so. There is no key involved: it is obfuscation, not encryption.
//
// The scale reports each segment as a 32-bit word. Decoded, the value is in 0.1 ohm.

namespace RuScales.Protocol;

/// <summary>A decoded set of ten segment impedances, in ohms.</summary>
/// <param name="RightArm20">20 kHz right arm.</param>
/// <param name="LeftArm20">20 kHz left arm.</param>
/// <param name="Trunk20">20 kHz trunk.</param>
/// <param name="RightLeg20">20 kHz right leg.</param>
/// <param name="LeftLeg20">20 kHz left leg.</param>
/// <param name="RightArm100">100 kHz right arm.</param>
/// <param name="LeftArm100">100 kHz left arm.</param>
/// <param name="Trunk100">100 kHz trunk.</param>
/// <param name="RightLeg100">100 kHz right leg.</param>
/// <param name="LeftLeg100">100 kHz left leg.</param>
public readonly record struct ImpedanceSet(
    double RightArm20,
    double LeftArm20,
    double Trunk20,
    double RightLeg20,
    double LeftLeg20,
    double RightArm100,
    double LeftArm100,
    double Trunk100,
    double RightLeg100,
    double LeftLeg100)
{
    /// <summary>
    /// The ten values in the order the body-composition core wants them (§5.2): all five segments at
    /// 20 kHz, then the same five at 100 kHz.
    /// </summary>
    public double[] InAlgorithmOrder() =>
    [
        RightArm20, LeftArm20, Trunk20, RightLeg20, LeftLeg20,
        RightArm100, LeftArm100, Trunk100, RightLeg100, LeftLeg100,
    ];

    /// <summary>
    /// True when every value is inside the core's input checks (§5.2): trunk 5-100 ohm, limbs 100-700 ohm.
    /// A measurement that fails this is usually poor grip or foot contact rather than a decode error.
    /// </summary>
    public bool IsPlausible()
    {
        static bool Limb(double z) => z is >= 100d and <= 700d;
        static bool Trunk(double z) => z is >= 5d and <= 100d;

        return Limb(RightArm20) && Limb(LeftArm20) && Limb(RightLeg20) && Limb(LeftLeg20)
               && Limb(RightArm100) && Limb(LeftArm100) && Limb(RightLeg100) && Limb(LeftLeg100)
               && Trunk(Trunk20) && Trunk(Trunk100);
    }
}

public static class Impedance
{
    /// <summary>
    /// Decodes one 32-bit word to tenths of an ohm. For nibbles n7..n0 (n0 least significant):
    /// <code>
    /// a = (n3 &lt;&lt; 4) | n1
    /// b = n5
    /// c = (n6 &lt;&lt; 12) | (n4 &lt;&lt; 8) | (n2 &lt;&lt; 4) | n0
    /// z = (ushort)((c - a * b) ^ a)
    /// </code>
    /// n7 is not used.
    /// </summary>
    public static ushort DecodeDeciOhm(uint encoded)
    {
        var n0 = (int)(encoded & 0xF);
        var n1 = (int)((encoded >> 4) & 0xF);
        var n2 = (int)((encoded >> 8) & 0xF);
        var n3 = (int)((encoded >> 12) & 0xF);
        var n4 = (int)((encoded >> 16) & 0xF);
        var n5 = (int)((encoded >> 20) & 0xF);
        var n6 = (int)((encoded >> 24) & 0xF);

        var a = (n3 << 4) | n1;
        var b = n5;
        var c = (n6 << 12) | (n4 << 8) | (n2 << 4) | n0;

        return (ushort)((c - a * b) ^ a);
    }

    /// <summary>Decodes one 32-bit word to ohms.</summary>
    public static double DecodeOhms(uint encoded) => DecodeDeciOhm(encoded) / 10.0;

    /// <summary>
    /// Produces a word that decodes back to <paramref name="deciOhm"/>.
    /// </summary>
    /// <remarks>
    /// The encoding is not injective — <c>a</c>, <c>b</c> and the unused n7 are free — so this does not
    /// necessarily reproduce the scale's own bytes, only a word that round-trips. It exists to build test
    /// vectors and to feed synthetic readings to the algorithm.
    /// </remarks>
    public static uint EncodeDeciOhm(ushort deciOhm, byte a = 0x5A, byte b = 0x7, byte spare = 0x0)
    {
        var bLow = b & 0xF;
        var c = ((deciOhm ^ a) + a * bLow) & 0xFFFF;

        var n0 = c & 0xF;
        var n2 = (c >> 4) & 0xF;
        var n4 = (c >> 8) & 0xF;
        var n6 = (c >> 12) & 0xF;
        var n1 = a & 0xF;
        var n3 = (a >> 4) & 0xF;
        var n5 = bLow;
        var n7 = spare & 0xF;

        return (uint)(
            (n7 << 28) | (n6 << 24) | (n5 << 20) | (n4 << 16) |
            (n3 << 12) | (n2 << 8) | (n1 << 4) | n0);
    }

    /// <summary>
    /// Decodes ten words given in the order the <c>FFF3</c> impedance frames and the stored history use
    /// (§3.2): 20/100 kHz pairs for right arm, left arm, trunk, right leg, left leg.
    /// </summary>
    public static ImpedanceSet DecodePairs(ReadOnlySpan<uint> pairs)
    {
        if (pairs.Length != 10)
            throw new ArgumentException("expected ten encoded impedances", nameof(pairs));

        return new ImpedanceSet(
            RightArm20: DecodeOhms(pairs[0]),
            RightArm100: DecodeOhms(pairs[1]),
            LeftArm20: DecodeOhms(pairs[2]),
            LeftArm100: DecodeOhms(pairs[3]),
            Trunk20: DecodeOhms(pairs[4]),
            Trunk100: DecodeOhms(pairs[5]),
            RightLeg20: DecodeOhms(pairs[6]),
            RightLeg100: DecodeOhms(pairs[7]),
            LeftLeg20: DecodeOhms(pairs[8]),
            LeftLeg100: DecodeOhms(pairs[9]));
    }
}
