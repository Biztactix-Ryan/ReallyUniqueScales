// The Lefu SDK's own encoding conventions (docs/protocol.md §3.2, "Frame format").
//
// The vendor builds every frame as an ASCII-hex string and converts it to bytes at the very end, so its
// helpers are all string operations with quirks worth reproducing exactly: padding truncates, integers are
// little-endian, and text is zero-padded on the right. We work in bytes and keep these helpers for the
// places where the quirk is load-bearing, plus hex conversion for tests and logging.
//
// Reference implementations: com.peng.ppscale.util.ByteUtil in the decompiled app.

using System.Text;

namespace RuScales.Protocol;

public static class VendorEncoding
{
    /// <summary>The scale's id fields are a fixed 64 bytes (<c>rq9.c</c>).</summary>
    public const int IdLength = 64;

    /// <summary>
    /// The MTU the SDK asks the BLE stack for (<c>rq9.b</c>). This is a request, not what to chunk with:
    /// chunk with the value from the scale's <c>0200</c> reply, and <see cref="FallbackMtu"/> until then.
    /// </summary>
    public const int DefaultMtu = 244;

    /// <summary>
    /// What the SDK chunks with before the <c>0200</c> reply arrives, and when that reply says 0.
    /// </summary>
    public const int FallbackMtu = 20;

    /// <summary>An absent id, sent as 64 zero bytes (<c>np9.f</c>).</summary>
    public static byte[] AbsentId() => new byte[IdLength];

    /// <summary>
    /// An absent user id in the delete path: <c>0xDE</c> then 63 zero bytes (<c>np9.g</c>, used by
    /// <c>rq9.a</c>). Everywhere else an absent id is <see cref="AbsentId"/>.
    /// </summary>
    public static byte[] AbsentUserIdForDelete()
    {
        var id = new byte[IdLength];
        id[0] = 0xDE;
        return id;
    }

    /// <summary>An absent member id in the delete and fingerprint paths: 64 <c>0xFF</c> bytes (<c>np9.e</c>).</summary>
    public static byte[] AbsentIdFf()
    {
        var id = new byte[IdLength];
        Array.Fill(id, (byte)0xFF);
        return id;
    }

    /// <summary>
    /// ASCII text padded with zero bytes to <paramref name="length"/>, truncated if longer.
    /// Mirrors <c>autoPadZero(stringToHexString(s), length * 2)</c>, which pads on the right and truncates.
    /// </summary>
    public static byte[] AsciiPadded(string? text, int length)
    {
        var buffer = new byte[length];
        if (string.IsNullOrEmpty(text))
            return buffer;

        // The vendor uses the platform charset; every id and name it sends this way is ASCII.
        var encoded = Encoding.UTF8.GetBytes(text);
        encoded.AsSpan(0, Math.Min(encoded.Length, length)).CopyTo(buffer);
        return buffer;
    }

    /// <summary>A 16-bit little-endian field (<c>hexToLittleEndianMode(autoLeftPadZero(decimal2Hex(n), 4))</c>).</summary>
    public static byte[] UInt16Le(int value) => [(byte)(value & 0xFF), (byte)((value >> 8) & 0xFF)];

    /// <summary>A 32-bit little-endian field (width 8 instead of 4).</summary>
    public static byte[] UInt32Le(long value) =>
    [
        (byte)(value & 0xFF),
        (byte)((value >> 8) & 0xFF),
        (byte)((value >> 16) & 0xFF),
        (byte)((value >> 24) & 0xFF),
    ];

    public static int ReadUInt16Le(ReadOnlySpan<byte> frame, int offset) =>
        frame[offset] | (frame[offset + 1] << 8);

    public static uint ReadUInt32Le(ReadOnlySpan<byte> frame, int offset) =>
        (uint)(frame[offset] | (frame[offset + 1] << 8) | (frame[offset + 2] << 16) | (frame[offset + 3] << 24));

    /// <summary>
    /// Weight as the scale wants it: <c>(kg + 0.005) * 100</c> truncated, little-endian u16 (<c>rq9.E</c>).
    /// The 0.005 makes the truncation round to the nearest 10 g.
    /// </summary>
    public static byte[] WeightCentikg(double kilograms) => UInt16Le((int)((kilograms + 0.005d) * 100d));

    /// <summary>
    /// XOR of every byte (<c>ByteUtil.getXorValue</c>). Used only by the auth packets; ordinary commands
    /// carry no checksum.
    /// </summary>
    public static byte Xor(ReadOnlySpan<byte> data)
    {
        byte result = 0;
        foreach (var b in data)
            result ^= b;
        return result;
    }

    /// <summary>
    /// Splits a payload for the data characteristic: each frame is <c>00 &lt;index&gt;</c> followed by
    /// <c>mtu - 2</c> payload bytes (<c>ByteUtil.subAccordToMTU</c>), so a frame is exactly the MTU.
    /// </summary>
    /// <remarks>
    /// The vendor formats the index with <c>decimal2Hex</c>, which widens to two bytes past 255. No payload
    /// we send comes close (a 983-byte user record is 55 chunks even at the fallback MTU), so this keeps
    /// the index one byte and refuses rather than silently emitting a different shape.
    /// <paramref name="mtu"/> has no default on purpose: it is whatever the scale's <c>0200</c> reply
    /// said, or <see cref="FallbackMtu"/> before that reply.
    /// </remarks>
    public static List<byte[]> Chunk(ReadOnlySpan<byte> payload, int mtu)
    {
        if (mtu < 4)
            throw new ArgumentOutOfRangeException(nameof(mtu), mtu, "MTU must leave room for the 2-byte header.");

        var perChunk = mtu - 2;
        var count = (payload.Length + perChunk - 1) / perChunk;
        if (count > 256)
            throw new ArgumentException($"payload needs {count} chunks; the one-byte index holds 256.", nameof(payload));

        var chunks = new List<byte[]>(count);
        for (var index = 0; index < count; index++)
        {
            var start = index * perChunk;
            var length = Math.Min(perChunk, payload.Length - start);
            var frame = new byte[length + 2];
            frame[0] = 0x00;
            frame[1] = (byte)index;
            payload.Slice(start, length).CopyTo(frame.AsSpan(2));
            chunks.Add(frame);
        }

        return chunks;
    }

    /// <summary>Reassembles <c>00 &lt;index&gt;</c> data frames by stripping the two-byte header.</summary>
    /// <param name="chunks">The data frames of one transfer, in arrival order.</param>
    /// <param name="dropRepeatedIndexes">
    /// Skip any frame whose index has already been seen in this transfer. The SDK does this for the
    /// per-user history fetch only (<c>m97.h</c>, state <c>rq9.n</c>), so pass true there: a repeated
    /// chunk would otherwise shift every record after it. Leave it false elsewhere, as the SDK does —
    /// a long transfer such as the device log legitimately wraps the one-byte index.
    /// </param>
    public static byte[] Reassemble(IEnumerable<byte[]> chunks, bool dropRepeatedIndexes = false)
    {
        using var buffer = new MemoryStream();
        var seen = dropRepeatedIndexes ? new HashSet<byte>() : null;
        foreach (var chunk in chunks)
        {
            if (chunk.Length < 2)
                throw new ArgumentException("data frame shorter than its header", nameof(chunks));
            if (seen is not null && !seen.Add(chunk[1]))
                continue;
            buffer.Write(chunk, 2, chunk.Length - 2);
        }

        return buffer.ToArray();
    }

    public static string ToHex(ReadOnlySpan<byte> data) => Convert.ToHexString(data);

    public static byte[] FromHex(string hex) => Convert.FromHexString(hex);

    /// <summary>Joins byte arrays, which frame building does constantly.</summary>
    public static byte[] Concat(params byte[][] parts)
    {
        var total = 0;
        foreach (var part in parts)
            total += part.Length;

        var result = new byte[total];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }

        return result;
    }
}
