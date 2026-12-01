namespace RuScales.Protocol.Tests;

public class TorreAuthTests
{
    private const string Mac = "88:4A:18:80:31:49";

    // From the independent Python reference: MD5 of the MAC, uppercase, separators stripped.
    private const string ExpectedKey = "DF4733C5F52AC56DECBF95AB01E4AAB8";

    private const string Nonce = "123e4567-e89b-1";

    [Fact]
    public void DeriveKey_is_the_md5_of_the_bare_uppercase_mac()
    {
        Assert.Equal(ExpectedKey, VendorEncoding.ToHex(TorreAuth.DeriveKey(Mac)));
    }

    [Fact]
    public void DeriveKey_ignores_separators_and_case()
    {
        Assert.Equal(ExpectedKey, VendorEncoding.ToHex(TorreAuth.DeriveKey("884a18803149")));
        Assert.Equal(ExpectedKey, VendorEncoding.ToHex(TorreAuth.DeriveKey("88-4a-18-80-31-49")));
    }

    [Fact]
    public void The_challenge_packets_match_the_reference()
    {
        // Independently computed: AES-128-CBC/PKCS7 with IV "2222222222222222", base64 of the ciphertext,
        // then the hex of that base64 text, split into 15-byte packets with a trailing xor.
        var packets = new TorreAuth(Mac, Nonce).Begin();

        Assert.Equal(2, packets.Count);
        Assert.Equal("C00200186A723332524B684443515575324A41FD", VendorEncoding.ToHex(packets[0]));
        Assert.Equal("C00201187A515839624E513D3DEC", VendorEncoding.ToHex(packets[1]));
    }

    [Fact]
    public void Every_packet_carries_the_payload_length_and_a_valid_xor()
    {
        var packets = new TorreAuth(Mac, Nonce).Begin();

        foreach (var packet in packets)
        {
            Assert.Equal(0xC0, packet[0]);
            Assert.Equal(packets.Count, packet[1]);
            Assert.Equal(0x18, packet[3]); // 24 bytes of base64 text
            Assert.Equal(packet[^1], VendorEncoding.Xor(packet.AsSpan(0, packet.Length - 1)));
        }

        Assert.Equal(0, packets[0][2]);
        Assert.Equal(1, packets[1][2]);
    }

    [Fact]
    public void Encrypt_and_decrypt_round_trip()
    {
        var auth = new TorreAuth(Mac, Nonce);
        var hex = auth.EncryptToHex("hello-scale");
        Assert.Equal("hello-scale", auth.DecryptFromHex(hex));
    }

    [Fact]
    public void A_full_exchange_produces_the_confirm_packets()
    {
        var auth = new TorreAuth(Mac, Nonce);
        _ = auth.Begin();

        // Build what the scale would send: its device UUID, encrypted the same way, as C1 packets.
        const string deviceUuid = "abcdef01-2345-6789";
        var response = Respond(auth, deviceUuid, 0xC1);

        IReadOnlyList<byte[]>? confirm = null;
        AuthProgress progress = AuthProgress.Ignored;
        foreach (var packet in response)
            progress = auth.Accept(packet, out confirm);

        Assert.Equal(AuthProgress.SendConfirm, progress);
        Assert.Equal(deviceUuid, auth.DeviceUuid);
        Assert.NotNull(confirm);
        Assert.All(confirm, p => Assert.Equal(0xC2, p[0]));

        // The confirm payload is the nonce and the device UUID joined with an underscore.
        var rebuilt = string.Concat(confirm.Select(p =>
            VendorEncoding.ToHex(p.AsSpan(4, p.Length - 5))));
        Assert.Equal($"{Nonce}_{deviceUuid}", auth.DecryptFromHex(rebuilt));
    }

    [Fact]
    public void Partial_responses_ask_for_more()
    {
        var auth = new TorreAuth(Mac, Nonce);
        _ = auth.Begin();

        var response = Respond(auth, "a-long-device-uuid-value", 0xC1);
        Assert.True(response.Count > 1, "expected a multi-packet response for this fixture");

        Assert.Equal(AuthProgress.NeedMore, auth.Accept(response[0], out var confirm));
        Assert.Null(confirm);
    }

    [Fact]
    public void A_success_result_is_recognised()
    {
        Assert.True(TorreAuth.IsSuccess(VendorEncoding.FromHex("C301000100")));
        Assert.True(TorreAuth.IsSuccess(VendorEncoding.FromHex("C30100010099")));
        Assert.False(TorreAuth.IsSuccess(VendorEncoding.FromHex("C301000101")));
    }

    [Fact]
    public void A_failure_result_reports_failure()
    {
        var auth = new TorreAuth(Mac, Nonce);
        Assert.Equal(AuthProgress.Failed, auth.Accept(VendorEncoding.FromHex("C3010001FF"), out _));
    }

    [Fact]
    public void An_unmodelled_auth_frame_is_ignored()
    {
        // 0xC5 is a token variant the app never completes.
        var auth = new TorreAuth(Mac, Nonce);
        Assert.Equal(AuthProgress.Ignored, auth.Accept(VendorEncoding.FromHex("C50100010000"), out _));
    }

    /// <summary>Builds the packets a scale would send for a given plaintext.</summary>
    private static IReadOnlyList<byte[]> Respond(TorreAuth auth, string plaintext, byte type) =>
        TorreAuth.Packetise(auth.EncryptToHex(plaintext), type);
}

public class TorreReplyTests
{
    [Fact]
    public void A_reply_splits_into_command_and_payload()
    {
        var reply = TorreReply.Parse(VendorEncoding.FromHex("05020204"), TorreChannel.Data);

        Assert.Equal(0x05, reply.Command);
        Assert.Equal<byte?>(0x02, reply.Sub);
        Assert.Equal<byte?>(0x04, reply.Result);
        Assert.False(reply.Succeeded);
    }

    [Fact]
    public void A_short_read_parses_what_arrived_instead_of_throwing()
    {
        // Declares three payload bytes but carries one.
        var reply = TorreReply.Parse(VendorEncoding.FromHex("050301"), TorreChannel.Data);
        Assert.Equal(0x05, reply.Command);
        Assert.Single(reply.Payload);
    }

    [Fact]
    public void Mtu_is_read_as_a_little_endian_u16()
    {
        var reply = TorreReply.Parse(VendorEncoding.FromHex("0202F400"), TorreChannel.Control);
        Assert.Equal(244, TorreReplyInterpreter.ReadMtu(reply));
    }

    [Fact]
    public void Bind_state_is_read_from_a_1C_reply()
    {
        Assert.True(TorreReplyInterpreter.ReadBindState(TorreReply.Parse(VendorEncoding.FromHex("1C020201"), TorreChannel.Control)));
        Assert.False(TorreReplyInterpreter.ReadBindState(TorreReply.Parse(VendorEncoding.FromHex("1C020200"), TorreChannel.Control)));
        Assert.Null(TorreReplyInterpreter.ReadBindState(TorreReply.Parse(VendorEncoding.FromHex("0202F400"), TorreChannel.Control)));
    }

    [Theory]
    [InlineData("05020200", UserRecordResult.Ok)]
    [InlineData("05020201", UserRecordResult.Failed)]
    [InlineData("05020202", UserRecordResult.UserSelecting)]
    [InlineData("05020203", UserRecordResult.NeedsNameBitmap)]
    [InlineData("05020204", UserRecordResult.StorageFull)]
    [InlineData("050202FF", UserRecordResult.LengthMismatch)]
    public void User_record_results_decode(string hex, UserRecordResult expected)
    {
        var reply = TorreReply.Parse(VendorEncoding.FromHex(hex), TorreChannel.Data);
        Assert.Equal(expected, TorreReplyInterpreter.ReadUserRecordResult(reply));
    }

    [Theory]
    [InlineData("05020700", SelectUserResult.Ok)]
    [InlineData("05020701", SelectUserResult.BadParameter)]
    [InlineData("05020702", SelectUserResult.UserNotFound)]
    public void Select_user_results_decode(string hex, SelectUserResult expected)
    {
        var reply = TorreReply.Parse(VendorEncoding.FromHex(hex), TorreChannel.Data);
        Assert.Equal(expected, TorreReplyInterpreter.ReadSelectUserResult(reply));
    }

    [Theory]
    [InlineData("05020400", DeleteUserResult.Ok)]
    [InlineData("05020402", DeleteUserResult.UserNotFound)]
    [InlineData("05020401", DeleteUserResult.Failed)]
    public void Delete_user_results_decode(string hex, DeleteUserResult expected)
    {
        var reply = TorreReply.Parse(VendorEncoding.FromHex(hex), TorreChannel.Data);
        Assert.Equal(expected, TorreReplyInterpreter.ReadDeleteUserResult(reply));
    }

    [Fact]
    public void Wifi_field_confirmations_name_the_field()
    {
        var domain = TorreReply.Parse(VendorEncoding.FromHex("03030" + "3" + "0200"), TorreChannel.Data);
        var confirmation = TorreReplyInterpreter.ReadWifiFieldConfirmation(domain);

        Assert.NotNull(confirmation);
        Assert.Equal(WifiField.Domain, confirmation.Value.Field);
        Assert.Equal(0x00, confirmation.Value.Code);
    }

    [Fact]
    public void Registration_results_distinguish_http_from_https()
    {
        var http = TorreReply.Parse(VendorEncoding.FromHex("0303040308"), TorreChannel.Data);
        var result = TorreReplyInterpreter.ReadWifiRegisterResult(http);
        Assert.NotNull(result);
        Assert.Equal(WifiRegisterResult.HttpError, result.Value.Result);
        Assert.Equal(0x08, result.Value.Detail);

        var ok = TorreReplyInterpreter.ReadWifiRegisterResult(
            TorreReply.Parse(VendorEncoding.FromHex("0303040000"), TorreChannel.Data));
        Assert.Equal(WifiRegisterResult.Registered, ok!.Value.Result);

        var https = TorreReplyInterpreter.ReadWifiRegisterResult(
            TorreReply.Parse(VendorEncoding.FromHex("0303040400"), TorreChannel.Data));
        Assert.Equal(WifiRegisterResult.HttpsError, https!.Value.Result);
    }

    [Fact]
    public void History_batch_status_says_whether_more_follows()
    {
        Assert.Equal(HistoryBatchStatus.MoreToCome,
            TorreReplyInterpreter.ReadHistoryBatchStatus(TorreReply.Parse(VendorEncoding.FromHex("02020A00"), TorreChannel.Data)));
        Assert.Equal(HistoryBatchStatus.Finished,
            TorreReplyInterpreter.ReadHistoryBatchStatus(TorreReply.Parse(VendorEncoding.FromHex("02020A01"), TorreChannel.Data)));
    }

    [Fact]
    public void A_user_list_payload_splits_into_ids()
    {
        var payload = VendorEncoding.Concat(
            [0x02],
            VendorEncoding.AsciiPadded("ryan", 64),
            VendorEncoding.AsciiPadded("kate", 64));

        var ids = TorreReplyInterpreter.ReadUserList(payload);

        Assert.Equal(["ryan", "kate"], ids);
    }

    [Fact]
    public void An_empty_user_list_is_empty()
    {
        Assert.Empty(TorreReplyInterpreter.ReadUserList([0x00]));
        Assert.Empty(TorreReplyInterpreter.ReadUserList([]));
    }

    [Fact]
    public void Data_chunks_and_auth_frames_are_told_apart()
    {
        Assert.True(TorreReplyInterpreter.IsDataChunk([0x00, 0x00, 0xAA]));
        Assert.False(TorreReplyInterpreter.IsDataChunk([0x05, 0x02, 0x02, 0x00]));

        Assert.True(TorreReplyInterpreter.IsAuthFrame([0xC1, 0x01, 0x00]));
        Assert.True(TorreReplyInterpreter.IsAuthFrame([0xC3, 0x01, 0x00]));
        Assert.True(TorreReplyInterpreter.IsAuthFrame([0xC5, 0x01, 0x00]));
        Assert.False(TorreReplyInterpreter.IsAuthFrame([0x05, 0x01, 0x00]));
    }
}

public class AdvertisedFlagTests
{
    [Fact]
    public void Flags_come_from_the_last_byte_of_the_advertisement()
    {
        var flags = TorreGatt.ReadAdvertisedFlags([0x11, 0x22, 0x20]);

        Assert.True(flags.NeedsAuth);
        Assert.False(flags.UsesHttps);
        Assert.False(flags.SupportsAdn);
        Assert.Equal(0x20, flags.Raw);
    }

    [Fact]
    public void All_three_flags_decode_independently()
    {
        Assert.True(TorreGatt.ReadAdvertisedFlags([0x40]).UsesHttps);
        Assert.True(TorreGatt.ReadAdvertisedFlags([0x80]).SupportsAdn);

        var all = TorreGatt.ReadAdvertisedFlags([0xE0]);
        Assert.True(all.NeedsAuth);
        Assert.True(all.UsesHttps);
        Assert.True(all.SupportsAdn);

        var none = TorreGatt.ReadAdvertisedFlags([0x00]);
        Assert.False(none.NeedsAuth);
        Assert.False(none.UsesHttps);
    }

    [Fact]
    public void Short_uuids_expand_to_the_sig_base()
    {
        Assert.Equal(Guid.Parse("0000fff0-0000-1000-8000-00805f9b34fb"), TorreGatt.Service);
        Assert.Equal(Guid.Parse("00002a19-0000-1000-8000-00805f9b34fb"), TorreGatt.BatteryLevel);
    }
}
