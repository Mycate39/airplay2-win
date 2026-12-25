using System.Buffers.Binary;
using System.Security.Cryptography;

namespace AirPlay2Win.Core.Audio;

/// <summary>Paquet audio RTP déchiffré.</summary>
public readonly record struct RtpAudioPacket(ushort Sequence, uint Timestamp, uint Ssrc, byte PayloadType, bool Marker, byte[] Payload)
{
    /// <summary>
    /// Flux buffered : numéro de séquence sur 24 bits, dont l'octet « marqueur + type » du RTP est le poids fort
    /// (celui des champs flushFromSeq et flushUntilSeq).
    /// </summary>
    public int Sequence24 => ((Marker ? 0x80 : 0) | PayloadType) << 16 | Sequence;
}

/// <summary>
/// Déchiffrement des paquets audio AirPlay 2 (flux realtime et buffered) :
///   [en-tête RTP 12 octets][données chiffrées][tag Poly1305 16 octets][nonce 8 octets]
///   clé = « shk » du SETUP, nonce = 4 octets nuls + les 8 derniers octets, AAD = octets 4 à 11 du RTP.
/// Cf. rtp.c (decipher_player_put_packet) et ap2_buffered_audio_processor.c de shairport-sync (MIT).
/// </summary>
public sealed class AudioPacketDecryptor : IDisposable
{
    private const int HeaderLength = 12, TagLength = 16, NonceLength = 8;
    private readonly ChaCha20Poly1305 _aead;

    public AudioPacketDecryptor(byte[] sessionKey)
    {
        if (sessionKey.Length != 32) throw new ArgumentException($"shk doit faire 32 octets (reçu {sessionKey.Length})");
        _aead = new ChaCha20Poly1305(sessionKey);
    }

    /// <summary>Renvoie le paquet déchiffré, ou null si le paquet est trop court ou le tag invalide.</summary>
    public RtpAudioPacket? Decrypt(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < HeaderLength + TagLength + NonceLength) return null;
        var cipherLength = packet.Length - HeaderLength - TagLength - NonceLength;

        Span<byte> nonce = stackalloc byte[12];
        nonce.Clear();
        packet[^NonceLength..].CopyTo(nonce[4..]);

        var plain = new byte[cipherLength];
        try
        {
            _aead.Decrypt(nonce,
                packet.Slice(HeaderLength, cipherLength),
                packet.Slice(HeaderLength + cipherLength, TagLength),
                plain,
                packet.Slice(4, 8));
        }
        catch (CryptographicException)
        {
            return null;
        }

        return new RtpAudioPacket(
            BinaryPrimitives.ReadUInt16BigEndian(packet[2..]),
            BinaryPrimitives.ReadUInt32BigEndian(packet[4..]),
            BinaryPrimitives.ReadUInt32BigEndian(packet[8..]),
            (byte)(packet[1] & 0x7F),
            (packet[1] & 0x80) != 0,
            plain);
    }

    public void Dispose() => _aead.Dispose();
}
