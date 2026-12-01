namespace RuScales.Protocol.Tests;

/// <summary>
/// These assert the exact byte strings the decompiled SDK sends, so they double as a transcription check on
/// docs/protocol.md §3.2. If one of these ever disagrees with a capture, the doc is wrong, not the scale.
/// </summary>
public class CommandTests
{
    private static string Hex(byte[] frame) => VendorEncoding.ToHex(frame);

    [Fact]
    public void Control_commands_match_the_sdk_literals()
    {
        Assert.Equal("0200", Hex(TorreCommands.GetMtu()));
        Assert.Equal("2400", Hex(TorreCommands.StartMeasure()));
        Assert.Equal("2800", Hex(TorreCommands.StopMeasure()));
        Assert.Equal("1000", Hex(TorreCommands.KeepAlive()));
        Assert.Equal("2700", Hex(TorreCommands.GetWifiMac()));
        Assert.Equal("0E0100", Hex(TorreCommands.GetWifiState()));
        Assert.Equal("1C020200", Hex(TorreCommands.GetBindState()));
        Assert.Equal("1C020101", Hex(TorreCommands.SetBindState(true)));
        Assert.Equal("1C020100", Hex(TorreCommands.SetBindState(false)));
        Assert.Equal("07020200", Hex(TorreCommands.GetImpedanceEnabled()));
        Assert.Equal("07020101", Hex(TorreCommands.SetImpedanceEnabled(true)));
        Assert.Equal("06020100", Hex(TorreCommands.SetHeartRateEnabled(false)));
        Assert.Equal("05020200", Hex(TorreCommands.GetUnit()));
        Assert.Equal("05020100", Hex(TorreCommands.SetUnit(TorreCommands.DisplayUnit.Kilograms)));
        Assert.Equal("05020101", Hex(TorreCommands.SetUnit(TorreCommands.DisplayUnit.Pounds)));
        Assert.Equal("4B020200", Hex(TorreCommands.GetPrivacyMode()));
        Assert.Equal("42020300", Hex(TorreCommands.GetSupportedLanguages()));
        Assert.Equal("03020200", Hex(TorreCommands.GetBrightness()));
        Assert.Equal("58020200", Hex(TorreCommands.GetSingleIndicator()));
        Assert.Equal("59020200", Hex(TorreCommands.GetGravityAcceleration()));
        Assert.Equal("31020200", Hex(TorreCommands.GetDemoMode()));
    }

    [Fact]
    public void Data_commands_match_the_sdk_literals()
    {
        Assert.Equal("05020500", Hex(TorreCommands.ListUsers()));
        Assert.Equal("05020501", Hex(TorreCommands.AcknowledgeUserList()));
        Assert.Equal("050102", Hex(TorreCommands.ConfirmUserRecord()));
        Assert.Equal("050107", Hex(TorreCommands.ConfirmSelectUser()));
        Assert.Equal("050104", Hex(TorreCommands.ConfirmDeleteUser()));
        Assert.Equal("020108", Hex(TorreCommands.ConfirmUserHistory()));
        Assert.Equal("020109", Hex(TorreCommands.RequestUserHistory()));
        Assert.Equal("02020A00", Hex(TorreCommands.AcknowledgeHistory()));
        Assert.Equal("020105", Hex(TorreCommands.RequestAllHistory()));
        Assert.Equal("030101", Hex(TorreCommands.BeginWifiConfig()));
        Assert.Equal("030103", Hex(TorreCommands.ConfirmWifiField()));
        Assert.Equal("030104", Hex(TorreCommands.RegisterWithServer()));
        Assert.Equal("030105", Hex(TorreCommands.ExitWifiConfig()));
        Assert.Equal("040101", Hex(TorreCommands.ListWifiNetworks()));
        Assert.Equal("040102", Hex(TorreCommands.AcknowledgeWifiNetworks()));
        Assert.Equal("0303060001", Hex(TorreCommands.GetConfiguredSsid()));
        Assert.Equal("0303060100", Hex(TorreCommands.AcknowledgeConfiguredSsid()));
        Assert.Equal("010101", Hex(TorreCommands.BeginDeviceLog()));
        Assert.Equal("010103", Hex(TorreCommands.EndDeviceLog()));
        Assert.Equal("0A0102", Hex(TorreCommands.ConfirmSevenDayWeights()));
    }

    [Fact]
    public void Destructive_commands_match_the_sdk_literals()
    {
        Assert.Equal("0900", Hex(TorreCommands.Destructive.FactoryReset()));
        Assert.Equal("160100", Hex(TorreCommands.Destructive.DeleteAllUsers()));
        Assert.Equal("160101", Hex(TorreCommands.Destructive.DeleteAllUsersUnlimited()));
        Assert.Equal("0B00", Hex(TorreCommands.Destructive.StartLocalOta()));
        Assert.Equal("0F0100", Hex(TorreCommands.Destructive.StartUserOta()));
        Assert.Equal("0F0101", Hex(TorreCommands.Destructive.StartTestOta()));
    }

    [Fact]
    public void BeginSelectUser_announces_the_128_byte_identity()
    {
        // The SDK literal is 0503068000: 0x0080 = 128, little-endian.
        Assert.Equal("0503068000", Hex(TorreCommands.BeginSelectUser()));
    }

    [Fact]
    public void BeginSevenDayWeights_announces_175_bytes()
    {
        // The SDK literal is 0A0301AF00: 0x00AF = 175.
        Assert.Equal("0A0301AF00", Hex(TorreCommands.BeginSevenDayWeights()));
        Assert.Equal(175, UserRecord.SevenDayLength);
    }

    [Fact]
    public void BeginUserHistory_announces_the_64_byte_user_id()
    {
        // 0203074000: 0x0040 = 64.
        Assert.Equal("0203074000", Hex(TorreCommands.BeginUserHistory()));
    }

    [Fact]
    public void BeginDeleteUser_announces_128_bytes()
    {
        Assert.Equal("0503038000", Hex(TorreCommands.BeginDeleteUser()));
    }

    [Fact]
    public void BeginUserRecord_announces_the_records_byte_count()
    {
        var record = new byte[UserRecord.FullLength];

        // 983 = 0x03D7, little-endian D7 03.
        Assert.Equal("050301D703", Hex(TorreCommands.BeginUserRecord(record)));
    }

    [Fact]
    public void Wifi_field_announcements_carry_the_terminated_length()
    {
        var host = TorreCommands.NullTerminated("scales.local");
        Assert.Equal(13, host.Length);

        Assert.Equal("030402020D00", Hex(TorreCommands.BeginWifiDomain(host)));
        Assert.Equal("030402000D00", Hex(TorreCommands.BeginWifiSsid(host)));
        Assert.Equal("030402010D00", Hex(TorreCommands.BeginWifiPassword(host)));
    }

    [Fact]
    public void NullTerminated_is_ascii_plus_a_terminator()
    {
        Assert.Equal("7279616E00", Hex(TorreCommands.NullTerminated("ryan")));
    }

    // From the independent reference: 2026-11-25T09:00:00Z (epoch 1795590000).
    [Fact]
    public void SyncTime_encodes_a_positive_offset()
    {
        var frame = TorreCommands.SyncTime(DateTimeOffset.FromUnixTimeSeconds(1795590000), TimeSpan.FromHours(11));
        Assert.Equal("04067087066B0B01", Hex(frame));
    }

    [Fact]
    public void SyncTime_encodes_a_negative_half_hour_offset()
    {
        // Whole hours in the low seven bits with bit 7 as the sign, and the half hour folded into the
        // seconds: 0x83 = -3 hours, seconds reduced by 1800.
        var frame = TorreCommands.SyncTime(
            DateTimeOffset.FromUnixTimeSeconds(1795590000),
            -(TimeSpan.FromHours(3) + TimeSpan.FromMinutes(30)));
        Assert.Equal("04066880066B8301", Hex(frame));
    }

    [Fact]
    public void SyncTime_flag_distinguishes_the_clock_format()
    {
        var at24 = TorreCommands.SyncTime(DateTimeOffset.FromUnixTimeSeconds(1795590000), TimeSpan.Zero);
        var at12 = TorreCommands.SyncTime(DateTimeOffset.FromUnixTimeSeconds(1795590000), TimeSpan.Zero, false);
        Assert.EndsWith("01", Hex(at24));
        Assert.EndsWith("00", Hex(at12));
    }

    [Fact]
    public void SetBabyMode_sends_a_zero_weight_for_the_first_step()
    {
        // Step 0 sends 0000 regardless of the weight passed.
        Assert.Equal("2E050101000000", Hex(TorreCommands.SetBabyMode(true, 0, 12.3)));

        // Step 1 sends (10.0 + 0.005) * 100 = 1000 = 0x03E8, little-endian.
        Assert.Equal("2E05010101E803", Hex(TorreCommands.SetBabyMode(true, 1, 10.0)));
    }

    [Fact]
    public void SetRgb_carries_two_flags_and_three_colours()
    {
        var frame = TorreCommands.SetRgb(true, false, (0xFF, 0x00, 0x00), (0x00, 0xFF, 0x00), (0x00, 0x00, 0xFF));
        Assert.Equal("390B0100FF000000FF000000FF", Hex(frame));
    }

    [Fact]
    public void Every_command_declares_its_own_payload_length()
    {
        // The second byte is a length; a transcription slip would show up here.
        byte[][] frames =
        [
            TorreCommands.GetMtu(), TorreCommands.StartMeasure(), TorreCommands.StopMeasure(),
            TorreCommands.KeepAlive(), TorreCommands.GetWifiMac(), TorreCommands.GetWifiState(),
            TorreCommands.GetBindState(), TorreCommands.SetBindState(true), TorreCommands.ListUsers(),
            TorreCommands.BeginSelectUser(), TorreCommands.ConfirmSelectUser(),
            TorreCommands.BeginUserRecord(new byte[UserRecord.FullLength]), TorreCommands.ConfirmUserRecord(),
            TorreCommands.BeginUserHistory(), TorreCommands.ConfirmUserHistory(),
            TorreCommands.BeginSevenDayWeights(), TorreCommands.AcknowledgeHistory(),
            TorreCommands.SyncTime(DateTimeOffset.UnixEpoch, TimeSpan.Zero),
            TorreCommands.SetUnit(TorreCommands.DisplayUnit.Kilograms),
            TorreCommands.SetBabyMode(true, 1, 10.0),
            TorreCommands.SetRgb(false, false, (1, 2, 3), (4, 5, 6), (7, 8, 9)),
            TorreCommands.GetConfiguredSsid(), TorreCommands.BeginWifiConfig(),
            TorreCommands.Destructive.FactoryReset(), TorreCommands.Destructive.DeleteAllUsers(),
        ];

        Assert.All(frames, frame => Assert.Equal(frame.Length - 2, frame[1]));
    }

    [Fact]
    public void Build_rejects_a_payload_too_long_for_the_length_byte()
    {
        Assert.Throws<ArgumentException>(() => TorreCommands.Build(0x05, new byte[256]));
    }

    [Fact]
    public void TouristUserId_is_sixty_four_zero_characters()
    {
        Assert.Equal(64, TorreCommands.TouristUserId.Length);
        Assert.All(TorreCommands.TouristUserId, c => Assert.Equal('0', c));
    }
}
