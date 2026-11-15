namespace AirPlay2Win.Core.AirPlay;

/// <summary>
/// Bits « features » et « statusFlags » annoncés à iOS.
/// Valeur reprise telle quelle de shairport-sync (shairport.c, MIT), connue pour être groupable
/// avec un HomePod : 0x00010340401C4A00 | bit 46 | bit 47.
/// Ne modifier qu'un bit à la fois, en testant à chaque fois.
/// </summary>
public static class AirPlayFeatures
{
    public const ulong ShairportSyncBase = 0x00010340401C4A00UL;
    public const ulong Bit46HomeKitPairing = 1UL << 46;
    public const ulong Bit47 = 1UL << 47;
    public const ulong Bit50PlistMetadata = 1UL << 50;

    public const ulong Default = ShairportSyncBase | Bit46HomeKitPairing | Bit47; // 0x0001C340401C4A00

    /// <summary>statusFlags : bit 2 = « câble audio branché ».</summary>
    public const uint StatusFlags = 1u << 2;

    /// <summary>Formats acceptés pour un flux realtime (type 96) : ALAC/44100/S16/2.</summary>
    public const ulong AudioStreamFormats = 0x40000;

    /// <summary>
    /// Formats acceptés pour un flux buffered (type 103) :
    /// AAC-LC/44.1k/F24/2, ALAC/44100/S16/2, AAC-LC/48k/F24/2 (pas d'ALAC 48k pour l'instant).
    /// </summary>
    public const ulong BufferStreamFormats = 0x00000400000UL | 0x40000UL | 0x00000800000UL;

    /// <summary>Format mDNS : 32 bits bas d'abord, « 0x401C4A00,0x1C340 ».</summary>
    public static string ToTxt(ulong features) =>
        $"0x{features & 0xFFFFFFFF:X},0x{features >> 32:X}";

    /// <summary>Champ fex : base64 des 8 octets little-endian, sans le remplissage « = ».</summary>
    public static string ToFex(ulong features) =>
        Convert.ToBase64String(BitConverter.GetBytes(features)).TrimEnd('=');
}
