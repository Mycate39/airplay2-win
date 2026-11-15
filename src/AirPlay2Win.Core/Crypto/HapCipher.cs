using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace AirPlay2Win.Core.Crypto;

public static class Hkdf512
{
    /// <summary>HKDF-SHA512 (RFC 5869) avec sel et info en ASCII (sans NUL final).</summary>
    public static byte[] Derive(byte[] ikm, string salt, string info, int length = 32) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA512, ikm, length, Encoding.ASCII.GetBytes(salt), Encoding.ASCII.GetBytes(info));
}

/// <summary>
/// Canal chiffré « HAP » utilisé après l'appairage (contrôle RTSP et événements) :
///   trame = [longueur uint16 LE][chiffré (≤ 1024 octets)][tag Poly1305 16 octets]
///   AAD = les 2 octets de longueur ; nonce = 4 octets nuls + compteur 64 bits LE, un compteur par sens.
/// Cf. pair_ap/pair_homekit.c encrypt()/decrypt() (MIT).
/// </summary>
public sealed class HapCipher : IDisposable
{
    public const int MaxBlock = 0x400;
    private const int TagLength = 16;

    private readonly ChaCha20Poly1305 _enc;
    private readonly ChaCha20Poly1305 _dec;
    private ulong _encCounter;
    private ulong _decCounter;
    private readonly List<byte> _pending = new();

    public HapCipher(byte[] encryptKey, byte[] decryptKey)
    {
        _enc = new ChaCha20Poly1305(encryptKey);
        _dec = new ChaCha20Poly1305(decryptKey);
    }

    /// <summary>
    /// Canal de contrôle RTSP, côté récepteur : on chiffre avec « Control-Read-Encryption-Key »
    /// (ce que l'émetteur lit) et on déchiffre avec « Control-Write-Encryption-Key ».
    /// </summary>
    public static HapCipher ForControlChannel(byte[] sharedSecret) => new(
        Hkdf512.Derive(sharedSecret, "Control-Salt", "Control-Read-Encryption-Key"),
        Hkdf512.Derive(sharedSecret, "Control-Salt", "Control-Write-Encryption-Key"));

    /// <summary>Canal d'événements (connexion inverse), côté récepteur (canal 4 de pair_ap).</summary>
    public static HapCipher ForEventChannel(byte[] sharedSecret) => new(
        Hkdf512.Derive(sharedSecret, "Events-Salt", "Events-Write-Encryption-Key"),
        Hkdf512.Derive(sharedSecret, "Events-Salt", "Events-Read-Encryption-Key"));

    public byte[] Encrypt(ReadOnlySpan<byte> plain)
    {
        using var ms = new MemoryStream();
        Span<byte> nonce = stackalloc byte[12];
        Span<byte> aad = stackalloc byte[2];
        Span<byte> tag = stackalloc byte[TagLength];
        for (var off = 0; off < plain.Length || (off == 0 && plain.Length == 0); off += MaxBlock)
        {
            var len = Math.Min(MaxBlock, plain.Length - off);
            BinaryPrimitives.WriteUInt16LittleEndian(aad, (ushort)len);
            nonce.Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], _encCounter++);

            var cipher = new byte[len];
            _enc.Encrypt(nonce, plain.Slice(off, len), cipher, tag, aad);
            ms.Write(aad);
            ms.Write(cipher);
            ms.Write(tag);
            if (plain.Length == 0) break;
        }
        return ms.ToArray();
    }

    /// <summary>
    /// Ajoute des octets reçus et renvoie tout le texte clair des trames complètes.
    /// Les trames incomplètes restent en attente. Lève CryptographicException si un tag est faux.
    /// </summary>
    public byte[] Decrypt(ReadOnlySpan<byte> received)
    {
        foreach (var b in received) _pending.Add(b);
        using var output = new MemoryStream();
        Span<byte> nonce = stackalloc byte[12];
        while (_pending.Count >= 2)
        {
            int len = _pending[0] | (_pending[1] << 8);
            if (len > MaxBlock) throw new CryptographicException($"Trame chiffrée trop longue : {len}");
            var frame = 2 + len + TagLength;
            if (_pending.Count < frame) break;

            var bytes = _pending.GetRange(0, frame).ToArray();
            nonce.Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], _decCounter);
            var plain = new byte[len];
            _dec.Decrypt(nonce, bytes.AsSpan(2, len), bytes.AsSpan(2 + len, TagLength), plain, bytes.AsSpan(0, 2));
            _decCounter++;
            _pending.RemoveRange(0, frame);
            output.Write(plain);
        }
        return output.ToArray();
    }

    public int PendingBytes => _pending.Count;

    public void Dispose()
    {
        _enc.Dispose();
        _dec.Dispose();
    }
}
