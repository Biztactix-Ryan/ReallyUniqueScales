namespace RuScales.Protocol.Tests;

public class UserRecordTests
{
    private static UserProfile Sample() => new()
    {
        UserId = "ryan",
        MemberId = "ryan-main",
        AgeYears = 41,
        Sex = Sex.Male,
        HeightCm = 185,
        LastWeightKg = 95.0,
        AvatarIndex = 0,
        TargetWeightKg = 88.0,
        IdealWeightKg = 75.3,
        RecentWeights =
        [
            new PastWeight(95.4, DateTimeOffset.FromUnixTimeSeconds(1795590000)),
            new PastWeight(95.1, DateTimeOffset.FromUnixTimeSeconds(1795676400)),
        ],
    };

    [Fact]
    public void Full_record_is_983_bytes()
    {
        Assert.Equal(983, UserRecord.FullLength);
        Assert.Equal(983, UserRecord.BuildFull(Sample()).Length);
    }

    [Fact]
    public void Full_record_is_987_bytes_with_a_birthday()
    {
        var profile = new UserProfile
        {
            UserId = "ryan",
            AgeYears = 41,
            Sex = Sex.Male,
            HeightCm = 185,
            Birthday = new DateOnly(1985, 3, 14),
        };

        var record = UserRecord.BuildFull(profile, includeBirthday: true);
        Assert.Equal(987, record.Length);

        // Year little-endian (1985 = 0x07C1), then month and day as single bytes (14 = 0x0E).
        Assert.Equal("C107030E", VendorEncoding.ToHex(record.AsSpan(983, 4)));
    }

    [Fact]
    public void Fields_land_at_the_offsets_the_sdk_concatenates_them_in()
    {
        var record = UserRecord.BuildFull(Sample());

        Assert.Equal("7279616E", VendorEncoding.ToHex(record.AsSpan(0, 4)));        // userId, then zeroes
        Assert.Equal(0, record[4]);
        Assert.Equal("7279616E2D6D61696E", VendorEncoding.ToHex(record.AsSpan(64, 9))); // memberId
        Assert.Equal(41, record[128]);                                              // age
        Assert.Equal(1, record[129]);                                               // sex: male
        Assert.Equal(185, VendorEncoding.ReadUInt16Le(record, 130));                // height
        Assert.Equal(0, record[132]);                                               // athlete mode
        Assert.Equal(9500, VendorEncoding.ReadUInt16Le(record, 133));               // weight
        Assert.Equal(0, record[135]);                                               // avatar
        Assert.Equal(8800, VendorEncoding.ReadUInt16Le(record, 136));               // target weight
        Assert.Equal(7530, VendorEncoding.ReadUInt16Le(record, 138));               // ideal weight
        Assert.Equal(2, record[140]);                                               // history count
        Assert.Equal(9540, VendorEncoding.ReadUInt16Le(record, 141));               // first past weight
        Assert.Equal(9510, VendorEncoding.ReadUInt16Le(record, 143));
        Assert.Equal(0, VendorEncoding.ReadUInt16Le(record, 145));                  // padding
        Assert.Equal(1795590000u, VendorEncoding.ReadUInt32Le(record, 155));        // first timestamp
        Assert.Equal(1795676400u, VendorEncoding.ReadUInt32Le(record, 159));
        Assert.Equal(0u, VendorEncoding.ReadUInt32Le(record, 163));                 // padding
    }

    [Fact]
    public void Sex_is_one_for_male_and_zero_for_female()
    {
        Assert.Equal(1, UserRecord.BuildFull(Sample()).AsSpan()[129]);

        var female = new UserProfile { UserId = "x", AgeYears = 30, Sex = Sex.Female, HeightCm = 165 };
        Assert.Equal(0, UserRecord.BuildFull(female).AsSpan()[129]);
    }

    [Fact]
    public void Athlete_mode_is_sent_even_though_it_is_inert_for_this_model()
    {
        var profile = new UserProfile
        {
            UserId = "x",
            AgeYears = 30,
            Sex = Sex.Male,
            HeightCm = 180,
            AthleteMode = true,
        };
        Assert.Equal(1, UserRecord.BuildFull(profile).AsSpan()[132]);
    }

    [Fact]
    public void Target_and_ideal_weight_truncate_without_the_rounding_nudge()
    {
        // rq9.o multiplies by 100 and truncates; every other weight field adds 0.005 first.
        var profile = new UserProfile
        {
            UserId = "x",
            AgeYears = 30,
            Sex = Sex.Male,
            HeightCm = 180,
            LastWeightKg = 80.999,
            TargetWeightKg = 80.999,
            IdealWeightKg = 80.999,
        };

        var record = UserRecord.BuildFull(profile);
        Assert.Equal(8100, VendorEncoding.ReadUInt16Le(record, 133)); // last weight: nudged up
        Assert.Equal(8099, VendorEncoding.ReadUInt16Le(record, 136)); // target: truncated
        Assert.Equal(8099, VendorEncoding.ReadUInt16Le(record, 138)); // ideal: truncated
    }

    [Fact]
    public void Only_the_last_seven_past_weights_are_sent()
    {
        var weights = Enumerable.Range(0, 10)
            .Select(i => new PastWeight(90.0 + i, DateTimeOffset.FromUnixTimeSeconds(1795590000 + i)))
            .ToArray();

        var profile = new UserProfile
        {
            UserId = "x",
            AgeYears = 30,
            Sex = Sex.Male,
            HeightCm = 180,
            RecentWeights = weights,
        };

        var record = UserRecord.BuildFull(profile);
        Assert.Equal(7, record[140]);

        // The last seven are 93.0 kg upwards.
        Assert.Equal(9300, VendorEncoding.ReadUInt16Le(record, 141));
        Assert.Equal(9900, VendorEncoding.ReadUInt16Le(record, 141 + 6 * 2));
    }

    [Fact]
    public void Name_bitmap_is_padded_to_800_bytes_and_truncated_if_longer()
    {
        var profile = new UserProfile
        {
            UserId = "x",
            AgeYears = 30,
            Sex = Sex.Male,
            HeightCm = 180,
            NameBitmap = Enumerable.Repeat((byte)0xAA, 1200).ToArray(),
        };

        var record = UserRecord.BuildFull(profile);
        Assert.Equal(983, record.Length);
        Assert.Equal(0xAA, record[183]);
        Assert.Equal(0xAA, record[982]);
    }

    [Fact]
    public void A_blank_name_is_800_zero_bytes()
    {
        var record = UserRecord.BuildFull(Sample());
        Assert.All(record.Skip(183).Take(UserRecord.NameBitmapLength), b => Assert.Equal(0, b));
    }

    [Fact]
    public void Identity_is_two_64_byte_ids()
    {
        var identity = UserRecord.BuildIdentity("ryan", "ryan-main");

        Assert.Equal(128, identity.Length);
        Assert.Equal("7279616E", VendorEncoding.ToHex(identity.AsSpan(0, 4)));
        Assert.Equal(0, identity[4]);
        Assert.Equal("7279616E2D6D61696E", VendorEncoding.ToHex(identity.AsSpan(64, 9)));
    }

    [Fact]
    public void Identity_with_no_member_id_is_zero_filled()
    {
        var identity = UserRecord.BuildIdentity("ryan");
        Assert.All(identity.Skip(64), b => Assert.Equal(0, b));
    }

    [Fact]
    public void Delete_identity_uses_FF_for_an_absent_member_id()
    {
        // Which deletes every member of that user rather than one.
        var identity = UserRecord.BuildDeleteIdentity("ryan");
        Assert.All(identity.Skip(64), b => Assert.Equal(0xFF, b));

        var single = UserRecord.BuildDeleteIdentity("ryan", "ryan-main");
        Assert.Equal("7279616E2D6D61696E", VendorEncoding.ToHex(single.AsSpan(64, 9)));
    }

    [Fact]
    public void Short_record_is_135_bytes()
    {
        Assert.Equal(135, UserRecord.ShortLength);
        Assert.Equal(135, UserRecord.BuildShort(Sample()).Length);
    }

    [Fact]
    public void Seven_day_record_is_175_bytes_and_starts_with_the_identity()
    {
        var record = UserRecord.BuildSevenDayWeights(Sample());

        Assert.Equal(175, record.Length);
        Assert.Equal("7279616E", VendorEncoding.ToHex(record.AsSpan(0, 4)));
        Assert.Equal(8800, VendorEncoding.ReadUInt16Le(record, 128)); // target
        Assert.Equal(7530, VendorEncoding.ReadUInt16Le(record, 130)); // ideal
        Assert.Equal(0, record[132]);                                 // the fixed 00
        Assert.Equal(9540, VendorEncoding.ReadUInt16Le(record, 133)); // first past weight
        Assert.Equal(1795590000u, VendorEncoding.ReadUInt32Le(record, 147));
    }

    [Fact]
    public void A_record_chunks_into_five_frames_at_the_default_mtu()
    {
        var chunks = VendorEncoding.Chunk(UserRecord.BuildFull(Sample()), VendorEncoding.DefaultMtu);
        Assert.Equal(5, chunks.Count);
        Assert.Equal(UserRecord.FullLength, VendorEncoding.Reassemble(chunks).Length);
    }
}
