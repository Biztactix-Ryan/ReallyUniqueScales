// Every command the SDK sends (docs/protocol.md §3.2, "Commands on FFF1" and "Commands on FFF2").
//
// Frame shape is <command> <payload length> <payload>, with no checksum. Each method below is built from
// the SDK's own literal hex string so it can be checked against the decompiled source and the doc by eye;
// only the variable parts are computed. Commands followed by bulk data announce the payload's byte count as
// a little-endian u16, and the data then goes to TorreGatt.Data in VendorEncoding.Chunk frames.

using System.Text;

namespace RuScales.Protocol;

public static class TorreCommands
{
    /// <summary>
    /// A frame from the SDK's literal hex prefix plus any computed arguments. The literal already carries
    /// the command byte and its length, so <see cref="AssertWellFormed"/> is what checks the two agree.
    /// </summary>
    private static byte[] Literal(string hex, params byte[][] arguments)
    {
        var frame = VendorEncoding.Concat([VendorEncoding.FromHex(hex), .. arguments]);
        AssertWellFormed(frame, hex);
        return frame;
    }

    private static void AssertWellFormed(byte[] frame, string hex)
    {
        if (frame.Length < 2)
            throw new InvalidOperationException($"frame '{hex}' is shorter than a header");
        if (frame[1] != frame.Length - 2)
            throw new InvalidOperationException(
                $"frame '{hex}' declares {frame[1]} payload byte(s) but carries {frame.Length - 2}");
    }

    /// <summary>
    /// Builds an arbitrary frame: command byte, payload length, payload. For commands we have not wrapped.
    /// </summary>
    public static byte[] Build(byte command, params byte[] payload)
    {
        if (payload.Length > byte.MaxValue)
            throw new ArgumentException("payload longer than the one-byte length field", nameof(payload));
        return VendorEncoding.Concat([[command, (byte)payload.Length], payload]);
    }

    private static byte[] Flag(bool on) => [on ? (byte)0x01 : (byte)0x00];

    private static byte[] One(int value) => [(byte)value];

    // ---------------------------------------------------------------- control characteristic (FFF1)

    /// <summary>
    /// <c>0200</c>: ask the scale what MTU to chunk with. The reply carries it as a u16; use that rather
    /// than whatever the BLE stack negotiated.
    /// </summary>
    public static byte[] GetMtu() => Literal("0200");

    /// <summary>
    /// <c>0406</c>: set the clock. The scale has no other time source over Bluetooth and timestamps its
    /// stored history with this, so send it on every connect.
    /// </summary>
    /// <param name="now">The moment to set.</param>
    /// <param name="offset">The local UTC offset to tell the scale.</param>
    /// <param name="use24Hour">
    /// The vendor's <c>timeType</c> flag: type 0 sends <c>01</c>, anything else <c>00</c>. Which value means
    /// 24-hour is not stated in the SDK (§3.3), so this name is a guess the capture will settle.
    /// </param>
    public static byte[] SyncTime(DateTimeOffset now, TimeSpan offset, bool use24Hour = true)
    {
        // Seconds carry UTC plus the sub-hour part of the offset; whole hours go in their own byte with
        // bit 7 as the sign. Reproduced from DateUtil.getCmdSyncTimeCMDTorre.
        var wholeHours = (int)(offset.Ticks / TimeSpan.TicksPerHour);
        var subHourSeconds = (int)((offset - TimeSpan.FromHours(wholeHours)).Ticks / TimeSpan.TicksPerSecond);
        var seconds = now.ToUnixTimeSeconds() + subHourSeconds;
        var zone = (byte)((wholeHours < 0 ? 0x80 : 0x00) | (Math.Abs(wholeHours) & 0x7F));

        return Literal("0406", VendorEncoding.UInt32Le(seconds), [zone], Flag(use24Hour));
    }

    /// <summary>Convenience overload using this machine's current local offset.</summary>
    public static byte[] SyncTime(bool use24Hour = true)
    {
        var now = DateTimeOffset.Now;
        return SyncTime(now, now.Offset, use24Hour);
    }

    /// <summary>Unit shown on the scale's own display.</summary>
    public enum DisplayUnit
    {
        Kilograms = 0,
        Pounds = 1,
        Jin = 2,
        Stones = 3,
        StonesPounds = 4,
    }

    /// <summary><c>050201</c>: set the display unit.</summary>
    public static byte[] SetUnit(DisplayUnit unit) => Literal("050201", One((int)unit));

    /// <summary><c>05020200</c>: read the display unit.</summary>
    public static byte[] GetUnit() => Literal("05020200");

    /// <summary>
    /// <c>2400</c>: start a measurement. The vendor app always sends this and then re-selects the user
    /// (§3.3), so do the same.
    /// </summary>
    public static byte[] StartMeasure() => Literal("2400");

    /// <summary><c>2800</c>: stop measuring.</summary>
    public static byte[] StopMeasure() => Literal("2800");

    /// <summary><c>070201</c>: turn body-composition (impedance) measurement on or off.</summary>
    public static byte[] SetImpedanceEnabled(bool enabled) => Literal("070201", Flag(enabled));

    /// <summary><c>07020200</c>: read whether impedance measurement is enabled.</summary>
    public static byte[] GetImpedanceEnabled() => Literal("07020200");

    /// <summary><c>2C0201</c>: the second impedance switch (<c>controlImpendance2</c>).</summary>
    public static byte[] SetImpedanceEnabled2(bool enabled) => Literal("2C0201", Flag(enabled));

    /// <summary><c>060201</c>: turn heart-rate measurement on or off.</summary>
    public static byte[] SetHeartRateEnabled(bool enabled) => Literal("060201", Flag(enabled));

    /// <summary><c>06020200</c>: read whether heart-rate measurement is enabled.</summary>
    public static byte[] GetHeartRateEnabled() => Literal("06020200");

    /// <summary><c>1C020200</c>: read the bind flag. The app treats "not bound" as a factory reset (§3.3).</summary>
    public static byte[] GetBindState() => Literal("1C020200");

    /// <summary><c>1C0201</c>: set the bind flag, which the app does once at the end of setup.</summary>
    public static byte[] SetBindState(bool bound) => Literal("1C0201", Flag(bound));

    /// <summary>
    /// <c>1000</c>: keep-alive. The SDK sends this on a timer, skipping it during DFU and within three
    /// seconds of any traffic on the data characteristic.
    /// </summary>
    public static byte[] KeepAlive() => Literal("1000");

    /// <summary><c>2700</c>: read the WiFi chip's MAC.</summary>
    public static byte[] GetWifiMac() => Literal("2700");

    /// <summary><c>0E0100</c>: read the WiFi configuration state.</summary>
    public static byte[] GetWifiState() => Literal("0E0100");

    /// <summary><c>4B0201</c>: privacy ("no number") mode.</summary>
    public static byte[] SetPrivacyMode(bool enabled) => Literal("4B0201", Flag(enabled));

    /// <summary><c>4B020200</c>: read privacy mode.</summary>
    public static byte[] GetPrivacyMode() => Literal("4B020200");

    /// <summary><c>420201</c>: set the display language.</summary>
    public static byte[] SetLanguage(int language) => Literal("420201", One(language));

    /// <summary><c>42020200</c>: read the current language.</summary>
    public static byte[] GetLanguage() => Literal("42020200");

    /// <summary><c>42020300</c>: read the supported languages, as a bitmask.</summary>
    public static byte[] GetSupportedLanguages() => Literal("42020300");

    /// <summary><c>030201</c>: screen brightness.</summary>
    public static byte[] SetBrightness(int level) => Literal("030201", One(level));

    /// <summary><c>03020200</c>: read screen brightness.</summary>
    public static byte[] GetBrightness() => Literal("03020200");

    /// <summary><c>580201</c>: choose which single indicator the scale shows.</summary>
    public static byte[] SetSingleIndicator(int indicator) => Literal("580201", One(indicator));

    /// <summary><c>58020200</c>: read the single-indicator setting.</summary>
    public static byte[] GetSingleIndicator() => Literal("58020200");

    /// <summary><c>590201</c>: set the gravity-acceleration calibration.</summary>
    public static byte[] SetGravityAcceleration(int value) => Literal("590201", One(value));

    /// <summary><c>59020200</c>: read the gravity-acceleration calibration.</summary>
    public static byte[] GetGravityAcceleration() => Literal("59020200");

    /// <summary><c>310201</c>: demo mode.</summary>
    public static byte[] SetDemoMode(bool enabled) => Literal("310201", Flag(enabled));

    /// <summary><c>31020200</c>: read demo mode.</summary>
    public static byte[] GetDemoMode() => Literal("31020200");

    /// <summary><c>0102</c>: switch measurement mode.</summary>
    public static byte[] SwitchMode(int type, int mode) => Literal("0102", One(type), One(mode));

    /// <summary><c>2E0501</c>: baby / hold mode, with the step and the first-step weight.</summary>
    public static byte[] SetBabyMode(bool enabled, int step, double stepWeightKg) =>
        Literal("2E0501", Flag(enabled), One(step == 0 ? 0 : 1),
            step == 0 ? [0x00, 0x00] : VendorEncoding.WeightCentikg(stepWeightKg));

    /// <summary><c>390B</c>: set the two display flags and three colours.</summary>
    public static byte[] SetRgb(bool flagA, bool flagB,
        (byte R, byte G, byte B) normal, (byte R, byte G, byte B) gain, (byte R, byte G, byte B) loss) =>
        Literal("390B", Flag(flagA), Flag(flagB),
            [normal.R, normal.G, normal.B], [gain.R, gain.G, gain.B], [loss.R, loss.G, loss.B]);

    // ---------------------------------------------------------------- data characteristic (FFF2)

    /// <summary>
    /// <c>050301</c> + length: announce a user record. Send <paramref name="record"/> as chunked data, then
    /// <see cref="ConfirmUserRecord"/>.
    /// </summary>
    public static byte[] BeginUserRecord(ReadOnlySpan<byte> record) =>
        Literal("050301", VendorEncoding.UInt16Le(record.Length));

    /// <summary><c>050102</c>: confirm the user record. The reply says whether the scale accepted it.</summary>
    public static byte[] ConfirmUserRecord() => Literal("050102");

    /// <summary>
    /// <c>0503068000</c>: announce the 128-byte identity naming the user for this measurement. Send
    /// <see cref="UserRecord.BuildIdentity"/> as data, then <see cref="ConfirmSelectUser"/>. This is the
    /// trigger.
    /// </summary>
    public static byte[] BeginSelectUser() =>
        Literal("050306", VendorEncoding.UInt16Le(VendorEncoding.IdLength * 2));

    /// <summary><c>050107</c>: confirm the user selection.</summary>
    public static byte[] ConfirmSelectUser() => Literal("050107");

    /// <summary><c>05020500</c>: list the users stored on the scale.</summary>
    public static byte[] ListUsers() => Literal("05020500");

    /// <summary><c>05020501</c>: what the app sends to acknowledge the user list.</summary>
    public static byte[] AcknowledgeUserList() => Literal("05020501");

    /// <summary><c>0503038000</c>: announce a delete; follow with <see cref="UserRecord.BuildDeleteIdentity"/>.</summary>
    public static byte[] BeginDeleteUser() =>
        Literal("050303", VendorEncoding.UInt16Le(VendorEncoding.IdLength * 2));

    /// <summary><c>050104</c>: confirm the delete.</summary>
    public static byte[] ConfirmDeleteUser() => Literal("050104");

    /// <summary><c>0A0301AF00</c>: announce the seven-day weights record (175 bytes).</summary>
    public static byte[] BeginSevenDayWeights() =>
        Literal("0A0301", VendorEncoding.UInt16Le(UserRecord.SevenDayLength));

    /// <summary><c>0A0102</c>: confirm the seven-day weights.</summary>
    public static byte[] ConfirmSevenDayWeights() => Literal("0A0102");

    /// <summary>
    /// <c>0203074000</c>: announce the 64-byte user id whose stored history we want, then send
    /// <see cref="UserRecord.BuildHistoryUserId"/> as data. For readings the scale could not attribute,
    /// use <see cref="TouristUserId"/>.
    /// </summary>
    public static byte[] BeginUserHistory() =>
        Literal("020307", VendorEncoding.UInt16Le(VendorEncoding.IdLength));

    /// <summary><c>020108</c>: confirm the history request.</summary>
    public static byte[] ConfirmUserHistory() => Literal("020108");

    /// <summary><c>020109</c>: start the history transfer. Sent once; the batches then follow unprompted.</summary>
    public static byte[] RequestUserHistory() => Literal("020109");

    /// <summary>
    /// <c>02020A00</c>: acknowledge the history fetch. Sent once, after the final batch, not after each
    /// one (<see cref="TorreReplyInterpreter.ReadHistoryBatchStatus"/>).
    /// </summary>
    public static byte[] AcknowledgeHistory() => Literal("02020A00");

    /// <summary><c>020105</c>: fetch every stored reading for every user.</summary>
    public static byte[] RequestAllHistory() => Literal("020105");

    /// <summary>The id the SDK uses for unattributed ("tourist") readings: 64 ASCII <c>'0'</c> characters.</summary>
    public static string TouristUserId => new('0', VendorEncoding.IdLength);

    /// <summary><c>030101</c>: begin WiFi provisioning (§7).</summary>
    public static byte[] BeginWifiConfig() => Literal("030101");

    /// <summary>
    /// <c>03040202</c> + length: announce the upload hostname. The payload is the host as ASCII plus a
    /// <c>00</c> terminator, and the order the scale expects is domain, then SSID, then password.
    /// </summary>
    public static byte[] BeginWifiDomain(ReadOnlySpan<byte> terminatedHost) =>
        Literal("03040202", VendorEncoding.UInt16Le(terminatedHost.Length));

    /// <summary><c>03040200</c> + length: announce the SSID.</summary>
    public static byte[] BeginWifiSsid(ReadOnlySpan<byte> terminatedSsid) =>
        Literal("03040200", VendorEncoding.UInt16Le(terminatedSsid.Length));

    /// <summary><c>03040201</c> + length: announce the password.</summary>
    public static byte[] BeginWifiPassword(ReadOnlySpan<byte> terminatedPassword) =>
        Literal("03040201", VendorEncoding.UInt16Le(terminatedPassword.Length));

    /// <summary>ASCII text plus the <c>00</c> terminator the WiFi-config payloads carry.</summary>
    public static byte[] NullTerminated(string text) =>
        VendorEncoding.Concat(Encoding.UTF8.GetBytes(text), [0x00]);

    /// <summary><c>030103</c>: confirm the field just sent.</summary>
    public static byte[] ConfirmWifiField() => Literal("030103");

    /// <summary><c>030104</c>: tell the scale to join the network and register with the configured host.</summary>
    public static byte[] RegisterWithServer() => Literal("030104");

    /// <summary><c>030105</c>: leave WiFi configuration mode.</summary>
    public static byte[] ExitWifiConfig() => Literal("030105");

    /// <summary><c>040101</c>: ask the scale to scan for networks.</summary>
    public static byte[] ListWifiNetworks() => Literal("040101");

    /// <summary><c>040102</c>: acknowledge the network list.</summary>
    public static byte[] AcknowledgeWifiNetworks() => Literal("040102");

    /// <summary><c>0303060001</c>: read back the SSID the scale is configured with.</summary>
    public static byte[] GetConfiguredSsid() => Literal("0303060001");

    /// <summary><c>0303060100</c>: acknowledge the configured SSID.</summary>
    public static byte[] AcknowledgeConfiguredSsid() => Literal("0303060100");

    /// <summary><c>010101</c>: start downloading the scale's own debug log.</summary>
    public static byte[] BeginDeviceLog() => Literal("010101");

    /// <summary><c>010902</c>: echo the log's length and token back to start the transfer.</summary>
    public static byte[] RequestDeviceLog(ReadOnlySpan<byte> totalLength, ReadOnlySpan<byte> token) =>
        Literal("010902", totalLength.ToArray(), token.ToArray());

    /// <summary><c>010103</c>: finish the log transfer.</summary>
    public static byte[] EndDeviceLog() => Literal("010103");

    /// <summary>
    /// Commands that change the scale in ways we cannot undo, or that start a firmware update. Kept behind
    /// their own type so none of them is reachable by autocomplete. See docs/protocol.md §8: do not update
    /// the scale before the stock-firmware captures are done.
    /// </summary>
    public static class Destructive
    {
        /// <summary><c>0900</c>: factory reset.</summary>
        public static byte[] FactoryReset() => Literal("0900");

        /// <summary><c>160100</c>: delete every user stored on the scale.</summary>
        public static byte[] DeleteAllUsers() => Literal("160100");

        /// <summary><c>160101</c>: delete every user, on models with unlimited users.</summary>
        public static byte[] DeleteAllUsersUnlimited() => Literal("160101");

        /// <summary><c>0B00</c>: start a local OTA. The scale updates itself.</summary>
        public static byte[] StartLocalOta() => Literal("0B00");

        /// <summary><c>0F0100</c>: start a user OTA.</summary>
        public static byte[] StartUserOta() => Literal("0F0100");

        /// <summary><c>0F0101</c>: start a test OTA.</summary>
        public static byte[] StartTestOta() => Literal("0F0101");
    }
}
