// The connect-time authentication some Torre devices demand (docs/protocol.md §3.2, "Auth").
//
// Ported from usa/yn3/tra/osa in the decompiled SDK. It needs no server and no account: the key is derived
// from the scale's own MAC, so our client can do this unaided. Whether our unit requires it at all is
// readable from the advertisement before connecting (TorreGatt.ReadAdvertisedFlags).
//
// Shape of each packet: <type> <count> <index> <total> <up to 15 bytes> <xor of all preceding bytes>.
// The payload is, awkwardly, the hex encoding of the ASCII Base64 text of the AES ciphertext.

using System.Security.Cryptography;
using System.Text;

namespace RuScales.Protocol;

public sealed class TorreAuth
{
    private const byte TypeChallenge = 0xC0;
    private const byte TypeDeviceResponse = 0xC1;
    private const byte TypeConfirm = 0xC2;
    private const byte TypeResult = 0xC3;

    /// <summary>Bytes per packet payload: the SDK splits the hex string in 30-character pieces.</summary>
    private const int PayloadBytesPerPacket = 15;

    /// <summary>The fixed IV, as ASCII digits.</summary>
    private static readonly byte[] Iv = Encoding.ASCII.GetBytes("2222222222222222");

    private readonly byte[] _key;
    private readonly string _nonce;
    private readonly StringBuilder _deviceResponseHex = new();

    /// <param name="deviceMac">The scale's MAC, with or without separators.</param>
    /// <param name="nonce">
    /// The 15-character challenge. Defaults to the SDK's choice: the first 15 characters of a lowercase
    /// random UUID. Injectable so tests are deterministic.
    /// </param>
    public TorreAuth(string deviceMac, string? nonce = null)
    {
        _key = DeriveKey(deviceMac);
        _nonce = nonce ?? Guid.NewGuid().ToString().ToLowerInvariant()[..15];
    }

    /// <summary>The device UUID the scale returned, once the <c>C1</c> packets have all arrived.</summary>
    public string? DeviceUuid { get; private set; }

    /// <summary>
    /// The AES key: MD5 of the MAC as uppercase hex with no separators. The SDK formats the digest as a hex
    /// string and parses it straight back to bytes, so this is just the digest.
    /// </summary>
    public static byte[] DeriveKey(string deviceMac)
    {
        ArgumentException.ThrowIfNullOrEmpty(deviceMac);

        var normalised = deviceMac
            .Replace(":", string.Empty)
            .Replace("-", string.Empty)
            .ToUpperInvariant();

        return MD5.HashData(Encoding.UTF8.GetBytes(normalised));
    }

    /// <summary>The <c>C0</c> packets that open the exchange. Write them to <see cref="TorreGatt.Data"/>.</summary>
    public IReadOnlyList<byte[]> Begin() => Packetise(EncryptToHex(_nonce), TypeChallenge);

    /// <summary>
    /// Feeds a frame received on the data characteristic.
    /// </summary>
    /// <param name="frame">A frame whose first byte is <c>C1</c>, <c>C3</c> or <c>C5</c>.</param>
    /// <param name="confirm">
    /// The <c>C2</c> packets to send, once the scale's <c>C1</c> response is complete. Null otherwise.
    /// </param>
    /// <returns>
    /// <see cref="AuthProgress"/> saying whether to keep reading, send <paramref name="confirm"/>, or that
    /// the exchange has finished.
    /// </returns>
    public AuthProgress Accept(ReadOnlySpan<byte> frame, out IReadOnlyList<byte[]>? confirm)
    {
        confirm = null;
        if (frame.Length < 5)
            return AuthProgress.Ignored;

        switch (frame[0])
        {
            case TypeDeviceResponse:
                {
                    var count = frame[1];
                    var index = frame[2];
                    var payload = frame[4..^1];

                    if (index == 0)
                        _deviceResponseHex.Clear();
                    _deviceResponseHex.Append(VendorEncoding.ToHex(payload));

                    if (index != count - 1)
                        return AuthProgress.NeedMore;

                    DeviceUuid = DecryptFromHex(_deviceResponseHex.ToString());
                    confirm = Packetise(EncryptToHex($"{_nonce}_{DeviceUuid}"), TypeConfirm);
                    return AuthProgress.SendConfirm;
                }

            case TypeResult:
                return IsSuccess(frame) ? AuthProgress.Succeeded : AuthProgress.Failed;

            default:
                // 0xC5 is a token variant the app never completes (its auth code is always null), so there
                // is nothing to reproduce.
                return AuthProgress.Ignored;
        }
    }

    /// <summary>
    /// True when a <c>C3</c> frame reports success. The SDK matches the literal <c>C301000100</c>.
    /// </summary>
    public static bool IsSuccess(ReadOnlySpan<byte> frame) =>
        VendorEncoding.ToHex(frame).Contains("C301000100", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Encrypts, Base64s, then hex-encodes the Base64 *text* — the double encoding the SDK uses on the wire.
    /// </summary>
    internal string EncryptToHex(string plaintext)
    {
        using var aes = Aes.Create();
        aes.Key = _key;
        aes.IV = Iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;

        var cipher = aes.EncryptCbc(Encoding.UTF8.GetBytes(plaintext), Iv, PaddingMode.PKCS7);
        var base64 = Convert.ToBase64String(cipher);
        return VendorEncoding.ToHex(Encoding.ASCII.GetBytes(base64));
    }

    /// <summary>The inverse of <see cref="EncryptToHex"/>.</summary>
    internal string DecryptFromHex(string hex)
    {
        var base64 = Encoding.ASCII.GetString(VendorEncoding.FromHex(hex));

        using var aes = Aes.Create();
        aes.Key = _key;
        aes.IV = Iv;

        var plain = aes.DecryptCbc(Convert.FromBase64String(base64), Iv, PaddingMode.PKCS7);
        return Encoding.UTF8.GetString(plain);
    }

    /// <summary>
    /// Splits a hex payload into packets of the SDK's shape. <c>total</c> is the payload's length in bytes,
    /// repeated in every packet.
    /// </summary>
    internal static IReadOnlyList<byte[]> Packetise(string payloadHex, byte type)
    {
        var payload = VendorEncoding.FromHex(payloadHex);
        var count = (payload.Length + PayloadBytesPerPacket - 1) / PayloadBytesPerPacket;
        if (count > byte.MaxValue)
            throw new ArgumentException("payload needs more packets than the count field holds", nameof(payloadHex));

        var packets = new List<byte[]>(count);
        for (var index = 0; index < count; index++)
        {
            var start = index * PayloadBytesPerPacket;
            var length = Math.Min(PayloadBytesPerPacket, payload.Length - start);

            var packet = new byte[length + 5];
            packet[0] = type;
            packet[1] = (byte)count;
            packet[2] = (byte)index;
            packet[3] = (byte)payload.Length;
            payload.AsSpan(start, length).CopyTo(packet.AsSpan(4));
            packet[^1] = VendorEncoding.Xor(packet.AsSpan(0, packet.Length - 1));

            packets.Add(packet);
        }

        return packets;
    }
}

public enum AuthProgress
{
    /// <summary>Not an auth frame, or one we do not model.</summary>
    Ignored,

    /// <summary>More packets of the scale's response are still to come.</summary>
    NeedMore,

    /// <summary>Send the confirm packets, then wait for the result.</summary>
    SendConfirm,

    /// <summary>Authenticated. Carry on with MTU negotiation.</summary>
    Succeeded,

    /// <summary>The scale rejected us; the SDK disconnects at this point.</summary>
    Failed,
}
