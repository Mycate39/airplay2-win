using System.Security.Cryptography;
using System.Text.Json;
using AirPlay2Win.Core.Logging;
using Org.BouncyCastle.Crypto.Parameters;

namespace AirPlay2Win.Core.Config;

/// <summary>
/// Identité persistante du récepteur : elle doit rester stable d'un lancement à l'autre,
/// sinon iOS voit un nouvel appareil à chaque démarrage.
/// Stockée dans %LOCALAPPDATA%\AirPlay2Win\identity.json.
/// </summary>
public sealed class ReceiverIdentity
{
    /// <summary>Identifiant au format MAC « AA:BB:CC:DD:EE:FF » (TXT deviceid).</summary>
    public required string DeviceId { get; init; }

    /// <summary>Public identifier (TXT pi, gid au repos).</summary>
    public required Guid Pi { get; init; }

    /// <summary>Pairing identity (TXT psi).</summary>
    public required Guid Psi { get; init; }

    /// <summary>Graine de la clé Ed25519 long terme (32 octets).</summary>
    public required byte[] Ed25519Seed { get; init; }

    public byte[] Ed25519PublicKey => new Ed25519PrivateKeyParameters(Ed25519Seed, 0).GeneratePublicKey().GetEncoded();

    /// <summary>Clé publique en hexadécimal minuscule (TXT pk).</summary>
    public string PublicKeyHex => Convert.ToHexString(Ed25519PublicKey).ToLowerInvariant();

    /// <summary>deviceid sans les « : », utilisé comme préfixe du nom _raop._tcp.</summary>
    public string DeviceIdCompact => DeviceId.Replace(":", "");

    public static string DefaultPath => Path.Combine(AppPaths.DataDirectory, "identity.json");

    public static ReceiverIdentity LoadOrCreate(string? path = null, byte[]? preferredMac = null)
    {
        path ??= DefaultPath;
        if (File.Exists(path))
        {
            try
            {
                var dto = JsonSerializer.Deserialize<Dto>(File.ReadAllText(path));
                if (dto is not null && dto.Ed25519Seed is { Length: > 0 })
                {
                    var id = new ReceiverIdentity
                    {
                        DeviceId = dto.DeviceId,
                        Pi = dto.Pi,
                        Psi = dto.Psi,
                        Ed25519Seed = Convert.FromBase64String(dto.Ed25519Seed),
                    };
                    if (id.Ed25519Seed.Length == 32)
                    {
                        Log.Info("identite", $"Identité chargée depuis {path} (deviceid {id.DeviceId}).");
                        return id;
                    }
                }
                Log.Warn("identite", $"{path} invalide : une nouvelle identité est créée.");
            }
            catch (Exception ex)
            {
                Log.Error("identite", $"Lecture de {path} impossible, nouvelle identité", ex);
            }
        }

        var created = Create(preferredMac);
        Save(created, path);
        Log.Info("identite", $"Nouvelle identité créée (deviceid {created.DeviceId}) et enregistrée dans {path}.");
        return created;
    }

    public static ReceiverIdentity Create(byte[]? preferredMac = null)
    {
        byte[] mac;
        if (preferredMac is { Length: 6 } && preferredMac.Any(b => b != 0))
        {
            mac = preferredMac;
        }
        else
        {
            // MAC aléatoire « administrée localement » (bit 1 à 1, bit 0 à 0 = unicast).
            mac = RandomNumberGenerator.GetBytes(6);
            mac[0] = (byte)((mac[0] | 0x02) & 0xFE);
        }

        return new ReceiverIdentity
        {
            DeviceId = string.Join(':', mac.Select(b => b.ToString("X2"))),
            Pi = Guid.NewGuid(),
            Psi = Guid.NewGuid(),
            Ed25519Seed = RandomNumberGenerator.GetBytes(32),
        };
    }

    public static void Save(ReceiverIdentity id, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var dto = new Dto
        {
            DeviceId = id.DeviceId,
            Pi = id.Pi,
            Psi = id.Psi,
            Ed25519Seed = Convert.ToBase64String(id.Ed25519Seed),
        };
        File.WriteAllText(path, JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true }));
    }

    private sealed class Dto
    {
        public string DeviceId { get; set; } = "";
        public Guid Pi { get; set; }
        public Guid Psi { get; set; }
        public string Ed25519Seed { get; set; } = "";
    }
}
