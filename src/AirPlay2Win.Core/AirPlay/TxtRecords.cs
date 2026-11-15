using System.Text;
using AirPlay2Win.Core.Config;

namespace AirPlay2Win.Core.AirPlay;

/// <summary>
/// Construction des enregistrements TXT mDNS, d'après bonjour_strings.c de shairport-sync (MIT).
/// L'ordre est conservé (liste, pas dictionnaire) pour coller aux annonces de référence.
/// </summary>
public static class TxtRecords
{
    /// <summary>État de groupe, mis à jour après le SETUP (gid, gcgl).</summary>
    public sealed record GroupState(Guid? GroupId, bool GroupContainsGroupLeader);

    /// <summary>TXT du service _airplay._tcp.</summary>
    public static List<KeyValuePair<string, string>> AirPlay(ReceiverIdentity id, ReceiverSettings s, ulong features, GroupState? group = null)
    {
        var gid = group?.GroupId ?? id.Pi;
        return
        [
            new("acl", "0"),
            new("deviceid", id.DeviceId),
            new("fex", AirPlayFeatures.ToFex(features)),
            new("features", AirPlayFeatures.ToTxt(features)),
            new("flags", $"0x{AirPlayFeatures.StatusFlags:X}"),
            new("gid", gid.ToString()),
            new("igl", "0"),
            new("gcgl", group?.GroupContainsGroupLeader == true ? "1" : "0"),
            new("model", s.Model),
            new("protovers", "1.1"),
            new("pi", id.Pi.ToString()),
            new("psi", id.Psi.ToString()),
            new("pk", id.PublicKeyHex),
            new("srcvers", s.SourceVersion),
            new("fv", s.FirmwareVersion),
        ];
    }

    /// <summary>TXT du service _raop._tcp (compatibilité AirPlay 1 / découverte).</summary>
    public static List<KeyValuePair<string, string>> Raop(ReceiverIdentity id, ReceiverSettings s, ulong features)
    {
        return
        [
            new("cn", "0,1"),
            new("da", "true"),
            new("et", "0,1"),
            new("ft", AirPlayFeatures.ToTxt(features)),
            new("fv", s.FirmwareVersion),
            new("sf", $"0x{AirPlayFeatures.StatusFlags:X}"),
            new("md", "0,1,2"),
            new("am", s.Model),
            new("pk", id.PublicKeyHex),
            new("tp", "UDP"),
            new("vn", "65537"),
            new("vs", s.SourceVersion),
        ];
    }

    /// <summary>
    /// Encodage « fil » DNS d'un TXT : chaque entrée « clé=valeur » précédée de sa longueur sur 1 octet.
    /// Utilisé pour le champ txtAirPlay de GET /info.
    /// </summary>
    public static byte[] EncodeWire(IEnumerable<KeyValuePair<string, string>> entries)
    {
        using var ms = new MemoryStream();
        foreach (var (k, v) in entries)
        {
            var bytes = Encoding.UTF8.GetBytes($"{k}={v}");
            if (bytes.Length > 255) throw new ArgumentException($"Entrée TXT trop longue : {k}");
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }
        return ms.ToArray();
    }
}
