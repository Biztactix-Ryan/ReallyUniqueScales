// Replies from the scale on the control and data characteristics (docs/protocol.md §3.2).
//
// Ported from m97.W (FFF1) and m97.X / T / Q / M / U (FFF2). A reply has the same shape as a command —
// command byte, payload length, payload — with the sub-command echoed and a result code where there is one;
// 00 means success throughout.

namespace RuScales.Protocol;

/// <summary>
/// Which characteristic a reply arrived on. The same command byte means different things on each —
/// <c>02</c> is the MTU on control and stored history on data — so a reply cannot be read without it.
/// </summary>
public enum TorreChannel
{
    /// <summary><see cref="TorreGatt.Control"/> (<c>FFF1</c>), parsed by <c>m97.W</c>.</summary>
    Control,

    /// <summary><see cref="TorreGatt.Data"/> (<c>FFF2</c>), parsed by <c>m97.X</c>.</summary>
    Data,
}

/// <summary>A reply frame, before interpreting its payload.</summary>
/// <param name="Channel">The characteristic it arrived on.</param>
/// <param name="Command">The command byte being answered.</param>
/// <param name="Payload">Everything after the length byte.</param>
public readonly record struct TorreReply(TorreChannel Channel, byte Command, byte[] Payload)
{
    /// <summary>
    /// True for the control-characteristic commands whose reply is just a result code, with no
    /// sub-command in front of it: <c>04</c> sync time, <c>09</c> factory reset, <c>10</c> keep-alive,
    /// <c>16</c> delete all users, <c>24</c> start measure and <c>39</c> RGB. <c>m97.W</c> reads the result
    /// of these from byte 2, where every other reply has its sub-command.
    /// </summary>
    public bool IsResultOnly =>
        Channel == TorreChannel.Control && Command is 0x04 or 0x09 or 0x10 or 0x16 or 0x24 or 0x39;

    /// <summary>The sub-command, where the command group has one.</summary>
    public byte? Sub => !IsResultOnly && Payload.Length >= 1 ? Payload[0] : null;

    /// <summary>
    /// The result byte, where there is one: the byte after the sub-command, or the first payload byte for
    /// an <see cref="IsResultOnly"/> reply. <c>00</c> is success. For replies that carry a value instead
    /// (a get, the MTU, the WiFi MAC) this is that value's first byte, not a result — use the matching
    /// <see cref="TorreReplyInterpreter"/> method.
    /// </summary>
    public byte? Result => IsResultOnly
        ? (Payload.Length >= 1 ? Payload[0] : null)
        : (Payload.Length >= 2 ? Payload[1] : null);

    public bool Succeeded => Result == 0x00;

    public static TorreReply Parse(ReadOnlySpan<byte> frame, TorreChannel channel)
    {
        if (frame.Length < 2)
            throw new ArgumentException("reply shorter than a header", nameof(frame));

        var declared = frame[1];
        var available = frame.Length - 2;
        // Be lenient: a short read should surface as a parse of what arrived, not an exception, so the
        // first capture shows us the frame rather than a stack trace.
        var length = Math.Min(declared, available);
        return new TorreReply(channel, frame[0], frame.Slice(2, length).ToArray());
    }

    public override string ToString() =>
        $"{Channel} {Command:X2} [{VendorEncoding.ToHex(Payload)}]";
}

/// <summary>Result of writing a user record (<c>05 xx 02</c>), from <c>PPSyncUserErrorType</c>.</summary>
public enum UserRecordResult
{
    Ok = 0x00,
    Failed = 0x01,

    /// <summary>A user is being chosen on the scale itself; retry once that finishes.</summary>
    UserSelecting = 0x02,

    /// <summary>The scale wants the name bitmap synced.</summary>
    NeedsNameBitmap = 0x03,

    /// <summary>No room left for another user.</summary>
    StorageFull = 0x04,

    /// <summary>The announced length and what arrived did not match.</summary>
    LengthMismatch = 0xFF,
}

/// <summary>Result of naming the user for a measurement (<c>05 xx 07</c>).</summary>
public enum SelectUserResult
{
    Ok = 0x00,
    BadParameter = 0x01,

    /// <summary>Anything else: the scale does not know this user, so write the profile first.</summary>
    UserNotFound = 0xFF,
}

/// <summary>Result of deleting a user (<c>05 xx 04</c>).</summary>
public enum DeleteUserResult
{
    Ok = 0x00,
    UserNotFound = 0x02,
    Failed = 0xFF,
}

/// <summary>Which WiFi field a confirmation refers to (<c>03 xx 03 &lt;which&gt;</c>).</summary>
public enum WifiField
{
    Ssid = 0x00,
    Password = 0x01,
    Domain = 0x02,
}

/// <summary>
/// How registration with the configured host went (<c>03 xx 04</c>). These are the codes that tell us,
/// over Bluetooth, how far the scale got with our server — including whether it tried HTTP or HTTPS (§7.0).
/// </summary>
public enum WifiRegisterResult
{
    Registered = 0x00,
    Timeout = 0x01,
    CouldNotJoinRouter = 0x02,
    HttpError = 0x03,
    HttpsError = 0x04,
    ServerRefused = 0x05,

    /// <summary>A configuration step was missed, so the scale had nothing to register against.</summary>
    ConfigIncomplete = 0x06,
}

/// <summary>Whether a history batch was the last one (<c>02 xx 0A</c>).</summary>
public enum HistoryBatchStatus
{
    /// <summary>More batches follow for this user; the scale sends them unprompted.</summary>
    MoreToCome = 0x00,

    /// <summary>That was the last batch. Acknowledge it.</summary>
    Finished = 0xFF,
}

public static class TorreReplyInterpreter
{
    /// <summary>True when this is a bulk data frame on the data characteristic (<c>00 &lt;index&gt;</c>).</summary>
    public static bool IsDataChunk(ReadOnlySpan<byte> frame) => frame.Length >= 2 && frame[0] == 0x00;

    /// <summary>
    /// True when this frame belongs to the auth exchange and must go to <see cref="TorreAuth"/> rather
    /// than the reply dispatcher.
    /// </summary>
    public static bool IsAuthFrame(ReadOnlySpan<byte> frame) =>
        frame.Length >= 1 && frame[0] is 0xC1 or 0xC3 or 0xC5;

    /// <summary>
    /// The MTU the scale wants us to chunk with, from a <c>0200</c> reply (<c>02 02 &lt;u16 LE&gt;</c> on
    /// the control characteristic). The SDK accepts it only with a two-byte payload, and treats a value
    /// of 0 as <see cref="VendorEncoding.FallbackMtu"/>.
    /// </summary>
    public static int? ReadMtu(in TorreReply reply)
    {
        if (reply.Channel != TorreChannel.Control || reply.Command != 0x02 || reply.Payload.Length != 2)
            return null;

        var mtu = VendorEncoding.ReadUInt16Le(reply.Payload, 0);
        return mtu <= 0 ? VendorEncoding.FallbackMtu : mtu;
    }

    /// <summary>Whether the scale reports itself as bound, from a <c>1C020200</c> reply.</summary>
    public static bool? ReadBindState(in TorreReply reply)
    {
        if (reply.Channel != TorreChannel.Control || reply.Command != 0x1C || reply.Sub != 0x02 || reply.Result is null)
            return null;
        return reply.Result == 0x01;
    }

    public static UserRecordResult? ReadUserRecordResult(in TorreReply reply)
    {
        if (reply.Channel != TorreChannel.Data || reply.Command != 0x05 || reply.Sub != 0x02 || reply.Result is not { } code)
            return null;

        return code switch
        {
            0x00 => UserRecordResult.Ok,
            0x01 => UserRecordResult.Failed,
            0x02 => UserRecordResult.UserSelecting,
            0x03 => UserRecordResult.NeedsNameBitmap,
            0x04 => UserRecordResult.StorageFull,
            0xFF => UserRecordResult.LengthMismatch,
            _ => UserRecordResult.Failed,
        };
    }

    public static SelectUserResult? ReadSelectUserResult(in TorreReply reply)
    {
        if (reply.Channel != TorreChannel.Data || reply.Command != 0x05 || reply.Sub != 0x07 || reply.Result is not { } code)
            return null;

        return code switch
        {
            0x00 => SelectUserResult.Ok,
            0x01 => SelectUserResult.BadParameter,
            _ => SelectUserResult.UserNotFound,
        };
    }

    public static DeleteUserResult? ReadDeleteUserResult(in TorreReply reply)
    {
        if (reply.Channel != TorreChannel.Data || reply.Command != 0x05 || reply.Sub != 0x04 || reply.Result is not { } code)
            return null;

        return code switch
        {
            0x00 => DeleteUserResult.Ok,
            0x02 => DeleteUserResult.UserNotFound,
            _ => DeleteUserResult.Failed,
        };
    }

    /// <summary>
    /// Reads a WiFi-config field confirmation (<c>03 xx 03 &lt;field&gt; &lt;code&gt;</c>). A zero code is
    /// success.
    /// </summary>
    public static (WifiField Field, byte Code)? ReadWifiFieldConfirmation(in TorreReply reply)
    {
        if (reply.Channel != TorreChannel.Data || reply.Command != 0x03 || reply.Sub != 0x03 || reply.Payload.Length < 3)
            return null;
        return ((WifiField)reply.Payload[1], reply.Payload[2]);
    }

    /// <summary>
    /// Reads the registration outcome (<c>03 xx 04 &lt;result&gt; &lt;code&gt;</c>). The extra code carries
    /// the HTTP status or error detail when the result is an HTTP or HTTPS failure.
    /// </summary>
    public static (WifiRegisterResult Result, byte Detail)? ReadWifiRegisterResult(in TorreReply reply)
    {
        if (reply.Channel != TorreChannel.Data || reply.Command != 0x03 || reply.Sub != 0x04 || reply.Result is not { } code)
            return null;

        var detail = reply.Payload.Length >= 3 ? reply.Payload[2] : (byte)0;
        return ((WifiRegisterResult)code, detail);
    }

    /// <summary>
    /// Reads the end-of-batch marker of a history fetch (<c>02 xx 0A &lt;code&gt;</c>). After
    /// <see cref="HistoryBatchStatus.MoreToCome"/> send nothing: the scale carries on with the next batch
    /// by itself. Send <see cref="TorreCommands.AcknowledgeHistory"/> once, after
    /// <see cref="HistoryBatchStatus.Finished"/> — or straight away if no data arrived before this reply,
    /// which the SDK treats as finished whatever the code says (<c>m97.Q</c>).
    /// </summary>
    public static HistoryBatchStatus? ReadHistoryBatchStatus(in TorreReply reply)
    {
        if (reply.Channel != TorreChannel.Data || reply.Command != 0x02 || reply.Sub != 0x0A || reply.Result is not { } code)
            return null;
        return code == 0x00 ? HistoryBatchStatus.MoreToCome : HistoryBatchStatus.Finished;
    }

    /// <summary>
    /// Splits a user-list payload: a one-byte count, then 64-byte ids (<c>m97.Z</c>).
    /// </summary>
    public static IReadOnlyList<string> ReadUserList(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
            return [];

        var body = payload[1..];
        var count = body.Length / VendorEncoding.IdLength;
        var ids = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            var id = System.Text.Encoding.UTF8
                .GetString(body.Slice(i * VendorEncoding.IdLength, VendorEncoding.IdLength))
                .TrimEnd('\0');
            if (id.Length > 0)
                ids.Add(id);
        }

        return ids;
    }
}
