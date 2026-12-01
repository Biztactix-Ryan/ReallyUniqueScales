// The GATT table the Torre protocol lives on (docs/protocol.md §3.2, "Characteristics").
//
// Which characteristic does what is certain: yra.b() in the SDK binds them by UUID prefix.

namespace RuScales.Protocol;

public static class TorreGatt
{
    /// <summary>The scale's own service. Its presence is how we recognise a Torre device.</summary>
    public static readonly Guid Service = Short(0xFFF0);

    /// <summary>Settings and one-shot commands, written with a response. The scale replies here too.</summary>
    public static readonly Guid Control = Short(0xFFF1);

    /// <summary>
    /// The multi-step command set and all bulk data, in both directions. Also carries the auth packets and
    /// the DFU acknowledgements. Service discovery is treated as failed if this is missing.
    /// </summary>
    public static readonly Guid Data = Short(0xFFF2);

    /// <summary>
    /// The measurement stream: live weight, state and impedances. Subscribed as notify when the
    /// characteristic's properties include 0x10, otherwise as indicate.
    /// </summary>
    public static readonly Guid Measurement = Short(0xFFF3);

    public static readonly Guid BatteryService = Short(0x180F);
    public static readonly Guid BatteryLevel = Short(0x2A19);

    public static readonly Guid DeviceInformationService = Short(0x180A);
    public static readonly Guid ModelNumber = Short(0x2A24);
    public static readonly Guid SerialNumber = Short(0x2A25);

    /// <summary>Reads as <c>mcu.ble.wifi.res</c>, which is what the update API wants (§4.1).</summary>
    public static readonly Guid FirmwareRevision = Short(0x2A26);

    public static readonly Guid HardwareRevision = Short(0x2A27);
    public static readonly Guid SoftwareRevision = Short(0x2A28);

    /// <summary>Expands a 16-bit Bluetooth SIG short UUID to its full form.</summary>
    public static Guid Short(ushort assigned) =>
        new($"0000{assigned:X4}-0000-1000-8000-00805F9B34FB");

    /// <summary>
    /// Reads the flags the scale advertises in the last byte of its advertisement data (<c>u12.c</c>):
    /// whether it demands the connect-time auth, whether it wants https, and an "ADN" flag whose meaning
    /// we have not traced.
    /// </summary>
    public static AdvertisedFlags ReadAdvertisedFlags(ReadOnlySpan<byte> advertisementData)
    {
        if (advertisementData.IsEmpty)
            throw new ArgumentException("no advertisement data", nameof(advertisementData));

        var flags = advertisementData[^1];
        return new AdvertisedFlags(
            NeedsAuth: (flags & 0x20) == 0x20,
            UsesHttps: (flags & 0x40) == 0x40,
            SupportsAdn: (flags & 0x80) == 0x80,
            Raw: flags);
    }
}

/// <param name="NeedsAuth">The scale runs the AES handshake before MTU negotiation (<see cref="TorreAuth"/>).</param>
/// <param name="UsesHttps">The <c>httpType</c> bit: the scale expects https rather than plain http (§7.0).</param>
/// <param name="SupportsAdn">Meaning not traced.</param>
/// <param name="Raw">The whole byte, for logging.</param>
public readonly record struct AdvertisedFlags(bool NeedsAuth, bool UsesHttps, bool SupportsAdn, byte Raw);
