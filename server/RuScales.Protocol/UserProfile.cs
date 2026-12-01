// The user records the scale stores (docs/protocol.md §3.2, "Store or update a user").
//
// The scale keeps users itself, so a measurement is two steps: write the profile once, then name the user.
// Field order here is the concatenation order in rq9.m / rq9.l / rq9.n in the decompiled SDK.

namespace RuScales.Protocol;

public enum Sex
{
    /// <summary>Sent as 0 (<c>UserUtil.getEnumSex</c>).</summary>
    Female = 0,

    /// <summary>Sent as 1.</summary>
    Male = 1,
}

/// <summary>A past weigh-in, for the seven-day history the scale shows on its own screen.</summary>
/// <param name="Kilograms">Weight in kg.</param>
/// <param name="TakenAt">When it was taken; sent as unix seconds.</param>
public readonly record struct PastWeight(double Kilograms, DateTimeOffset TakenAt);

/// <summary>
/// Everything the scale is told about a user. <see cref="UserId"/> is the only field a measurement needs
/// afterwards, because the scale remembers the rest.
/// </summary>
public sealed class UserProfile
{
    /// <summary>Our own id for this person, up to 64 ASCII characters.</summary>
    public required string UserId { get; init; }

    /// <summary>The vendor's second id slot. Ours to use; may be the same as <see cref="UserId"/> or empty.</summary>
    public string MemberId { get; init; } = string.Empty;

    public required int AgeYears { get; init; }

    public required Sex Sex { get; init; }

    public required int HeightCm { get; init; }

    /// <summary>
    /// Sent to the scale, but inert for this model's calculation (§3.3): the 8-electrode algorithm has no
    /// athlete input. Keep it for the scale's own display only.
    /// </summary>
    public bool AthleteMode { get; init; }

    /// <summary>Last known weight, used by the scale to pick a user and to draw its trend.</summary>
    public double LastWeightKg { get; init; }

    /// <summary>Which built-in avatar the scale shows (<c>deviceHeaderIndex</c>).</summary>
    public int AvatarIndex { get; init; }

    public double TargetWeightKg { get; init; }

    public double IdealWeightKg { get; init; }

    /// <summary>Up to seven past weigh-ins; only the most recent seven are sent.</summary>
    public IReadOnlyList<PastWeight> RecentWeights { get; init; } = [];

    /// <summary>
    /// The name, already rendered to a 1-bit bitmap — the scale has a TFT but no font for arbitrary names
    /// (§3.2). Null or empty sends a blank name, which is fine. Padded or truncated to
    /// <see cref="UserRecord.NameBitmapLength"/>.
    /// </summary>
    public byte[]? NameBitmap { get; init; }

    /// <summary>
    /// Only sent to devices whose config asks for it (see <see cref="UserRecord.BuildFull"/>); most,
    /// the CF577 included, do not.
    /// </summary>
    public DateOnly? Birthday { get; init; }
}

public static class UserRecord
{
    /// <summary>Default <c>typeLen</c> for the name bitmap: 800 bytes at a 104x32 canvas.</summary>
    public const int NameBitmapLength = 800;

    /// <summary>Length of the full record with no birthday: 983 bytes.</summary>
    public const int FullLength = 64 + 64 + 1 + 1 + 2 + 1 + 2 + 1 + 2 + 2 + 1 + 14 + 28 + NameBitmapLength;

    /// <summary>Length of the short form used by sibling device families (<c>rq9.l</c>): 135 bytes.</summary>
    public const int ShortLength = 64 + 64 + 1 + 1 + 2 + 1 + 2;

    /// <summary>Length of the seven-day-weights record (<c>rq9.n</c>): 175 bytes.</summary>
    public const int SevenDayLength = 64 + 64 + 2 + 2 + 1 + 14 + 28;

    /// <summary>
    /// The full record for <c>050301</c> (<c>rq9.m</c>). 983 bytes, or 987 with a birthday — hence the MTU
    /// chunking.
    /// </summary>
    /// <param name="profile">The user.</param>
    /// <param name="nameBitmapLength">The device's <c>typeLen</c>; 800 unless its config overrides it.</param>
    /// <param name="includeBirthday">
    /// True for devices whose config asks for a birthday. The four-byte field is then always present,
    /// all zeros when the profile has none; for every other device it is absent whatever the profile
    /// says. The CF577's catalogue entry does not ask for it.
    /// </param>
    public static byte[] BuildFull(UserProfile profile, int nameBitmapLength = NameBitmapLength,
        bool includeBirthday = false)
    {
        ArgumentNullException.ThrowIfNull(profile);

        using var buffer = new MemoryStream(FullLength + 4);
        WriteIdentity(buffer, profile);
        WriteCore(buffer, profile);

        buffer.WriteByte((byte)profile.AvatarIndex);
        buffer.Write(WeightTruncated(profile.TargetWeightKg));
        buffer.Write(WeightTruncated(profile.IdealWeightKg));

        var recent = TakeRecent(profile.RecentWeights);
        buffer.WriteByte((byte)recent.Count);

        // Seven weights then seven timestamps, each block zero-padded to its full width.
        var weights = new byte[14];
        var timestamps = new byte[28];
        for (var i = 0; i < recent.Count; i++)
        {
            VendorEncoding.WeightCentikg(recent[i].Kilograms).CopyTo(weights, i * 2);
            VendorEncoding.UInt32Le(recent[i].TakenAt.ToUnixTimeSeconds()).CopyTo(timestamps, i * 4);
        }

        buffer.Write(weights);
        buffer.Write(timestamps);

        var bitmap = new byte[nameBitmapLength];
        if (profile.NameBitmap is { Length: > 0 } source)
            source.AsSpan(0, Math.Min(source.Length, nameBitmapLength)).CopyTo(bitmap);
        buffer.Write(bitmap);

        if (includeBirthday)
        {
            if (profile.Birthday is { } birthday)
            {
                buffer.Write(VendorEncoding.UInt16Le(birthday.Year));
                buffer.WriteByte((byte)birthday.Month);
                buffer.WriteByte((byte)birthday.Day);
            }
            else
            {
                buffer.Write(new byte[4]);
            }
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// The short record (<c>rq9.l</c>), used by sibling device families and by one named model. Kept for
    /// completeness; the CF577 uses <see cref="BuildFull"/>.
    /// </summary>
    public static byte[] BuildShort(UserProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        using var buffer = new MemoryStream(ShortLength);
        WriteIdentity(buffer, profile);
        WriteCore(buffer, profile);
        return buffer.ToArray();
    }

    /// <summary>The seven-day weights record for <c>0A0301</c> (<c>rq9.n</c>).</summary>
    public static byte[] BuildSevenDayWeights(UserProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        using var buffer = new MemoryStream(SevenDayLength);
        WriteIdentity(buffer, profile);
        buffer.Write(WeightTruncated(profile.TargetWeightKg));
        buffer.Write(WeightTruncated(profile.IdealWeightKg));
        buffer.WriteByte(0x00);

        var recent = TakeRecent(profile.RecentWeights);
        var weights = new byte[14];
        var timestamps = new byte[28];
        for (var i = 0; i < recent.Count; i++)
        {
            VendorEncoding.WeightCentikg(recent[i].Kilograms).CopyTo(weights, i * 2);
            VendorEncoding.UInt32Le(recent[i].TakenAt.ToUnixTimeSeconds()).CopyTo(timestamps, i * 4);
        }

        buffer.Write(weights);
        buffer.Write(timestamps);
        return buffer.ToArray();
    }

    /// <summary>
    /// The 128-byte identity payload: user id then member id, each 64 ASCII bytes zero-padded
    /// (<c>rq9.r</c>). This is what <c>050306</c> sends to name the user for a measurement. The history
    /// fetch (<c>020307</c>) does not use it: that sends the 64-byte user id alone
    /// (<see cref="BuildHistoryUserId"/>).
    /// </summary>
    public static byte[] BuildIdentity(string userId, string memberId = "") =>
        VendorEncoding.Concat(
            VendorEncoding.AsciiPadded(userId, VendorEncoding.IdLength),
            VendorEncoding.AsciiPadded(memberId, VendorEncoding.IdLength));

    /// <summary>
    /// The 64-byte payload for the history fetch (<c>mp9.b3</c>): the user id alone, zero-padded. Pass
    /// <see cref="TorreCommands.TouristUserId"/> for readings the scale could not attribute.
    /// </summary>
    public static byte[] BuildHistoryUserId(string userId) =>
        VendorEncoding.AsciiPadded(userId, VendorEncoding.IdLength);

    /// <summary>
    /// The identity payload for the delete path (<c>rq9.a</c>), where an empty member id is sent as 64
    /// <c>0xFF</c> bytes — which deletes every member of that user rather than one — and an empty user id
    /// as <c>0xDE</c> followed by zeros.
    /// </summary>
    public static byte[] BuildDeleteIdentity(string userId, string memberId = "") =>
        VendorEncoding.Concat(
            string.IsNullOrEmpty(userId)
                ? VendorEncoding.AbsentUserIdForDelete()
                : VendorEncoding.AsciiPadded(userId, VendorEncoding.IdLength),
            string.IsNullOrEmpty(memberId)
                ? VendorEncoding.AbsentIdFf()
                : VendorEncoding.AsciiPadded(memberId, VendorEncoding.IdLength));

    private static void WriteIdentity(Stream buffer, UserProfile profile)
    {
        buffer.Write(VendorEncoding.AsciiPadded(profile.UserId, VendorEncoding.IdLength));
        buffer.Write(VendorEncoding.AsciiPadded(profile.MemberId, VendorEncoding.IdLength));
    }

    private static void WriteCore(Stream buffer, UserProfile profile)
    {
        buffer.WriteByte((byte)profile.AgeYears);
        buffer.WriteByte((byte)profile.Sex);
        buffer.Write(VendorEncoding.UInt16Le(profile.HeightCm));
        buffer.WriteByte(profile.AthleteMode ? (byte)0x01 : (byte)0x00);
        buffer.Write(VendorEncoding.WeightCentikg(profile.LastWeightKg));
    }

    /// <summary>
    /// Target and ideal weight use <c>rq9.o</c>, which multiplies by 100 and truncates with no rounding
    /// nudge — unlike every other weight field.
    /// </summary>
    /// <remarks>
    /// The SDK does this in <c>BigDecimal</c> from the number's decimal string, so the arithmetic is exact:
    /// 75.3 gives 7530. Doing it in binary floating point would give 7529, because 75.3 * 100 lands just
    /// below. <see cref="decimal"/> reproduces the vendor's result.
    /// </remarks>
    private static byte[] WeightTruncated(double kilograms) =>
        VendorEncoding.UInt16Le((int)((decimal)kilograms * 100m));

    private static List<PastWeight> TakeRecent(IReadOnlyList<PastWeight> weights)
    {
        if (weights.Count <= 7)
            return [.. weights];

        // The SDK keeps the last seven.
        return [.. weights.Skip(weights.Count - 7)];
    }
}
