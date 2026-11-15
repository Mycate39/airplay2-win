using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace AirPlay2Win.Core.Crypto;

/// <summary>Groupe SRP (N, g) et fonction de hachage.</summary>
public sealed class SrpGroup
{
    public BigInteger N { get; }
    public BigInteger G { get; }
    public int NLength { get; }
    public HashAlgorithmName Hash { get; }

    public SrpGroup(string nHex, int g, HashAlgorithmName hash)
    {
        var nBytes = Convert.FromHexString(nHex);
        N = Srp6a.ToBig(nBytes);
        G = g;
        NLength = nBytes.Length;
        Hash = hash;
    }

    /// <summary>RFC 5054, groupe 3072 bits, g = 5, SHA-512 : celui de l'appairage HomeKit / AirPlay 2.</summary>
    public static SrpGroup HomeKit3072 { get; } = new(
        "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7EDEE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3BE39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA051015728E5A8AAAC42DAD33170D04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7DB3970F85A6E1E4C7ABF5AE8CDB0933D71E8C94E04A25619DCEE3D2261AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200CBBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFCE0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF",
        5, HashAlgorithmName.SHA512);

    /// <summary>RFC 5054, groupe 1024 bits, g = 2, SHA-1 : utilisé uniquement par les vecteurs de test de l'annexe B.</summary>
    public static SrpGroup Rfc5054Test1024 { get; } = new(
        "EEAF0AB9ADB38DD69C33F80AFA8FC5E860726187 75FF3C0B9EA2314C9C256576D674DF7496EA81D3383B4813D692C6E0E0D5D8E250B98BE48E495C1D6089DAD15DC7D7B46154D6B6CE8EF4AD69B15D4982559B297BCF1885C529F566660E57EC68EDBC3C05726CC02FD4CBF4976EAA9AFD5138FE8376435B9FC61D2FC0EB06E3".Replace(" ", ""),
        2, HashAlgorithmName.SHA1);
}

/// <summary>
/// Serveur SRP-6a, variante « csrp » utilisée par HomeKit (cf. pair_ap/pair_homekit.c, MIT) :
///   k = H(N | PAD(g)),  x = H(s | H(I ":" P)),  v = g^x,  B = k·v + g^b mod N,
///   u = H(PAD(A) | PAD(B)),  S = (A·v^u)^b mod N,  K = H(S),
///   M1 = H(H(N) xor H(g) | H(I) | s | A | B | K),  M2 = H(A | M1 | K).
/// Dans M1, M2 et K, les nombres sont hachés SANS remplissage (comme BN_bn2bin).
/// </summary>
public sealed class Srp6aServer
{
    private readonly SrpGroup _g;
    private readonly string _username;
    private readonly BigInteger _v;
    private readonly BigInteger _b;

    public byte[] Salt { get; }
    public BigInteger K_Multiplier { get; }
    public BigInteger X { get; }
    public BigInteger Verifier => _v;
    public BigInteger PublicB { get; }
    public byte[] PublicBBytes => Srp6a.ToBytes(PublicB);

    public BigInteger U { get; private set; }
    public BigInteger PremasterS { get; private set; }

    /// <summary>Clé de session K = H(S), disponible après <see cref="VerifyClient"/>.</summary>
    public byte[]? SessionKey { get; private set; }

    public Srp6aServer(SrpGroup group, string username, string password, byte[]? salt = null, byte[]? privateB = null)
    {
        _g = group;
        _username = username;

        if (salt is null)
        {
            // 16 octets ; premier octet non nul pour que bn2bin(s) côté iOS fasse bien 16 octets.
            salt = RandomNumberGenerator.GetBytes(16);
            if (salt[0] == 0) salt[0] = 1;
        }
        Salt = salt;

        K_Multiplier = Srp6a.ToBig(Srp6a.H(group.Hash, Srp6a.Pad(group.N, group.NLength), Srp6a.Pad(group.G, group.NLength)));
        X = Srp6a.ToBig(Srp6a.H(group.Hash, salt, Srp6a.H(group.Hash, Encoding.UTF8.GetBytes($"{username}:{password}"))));
        _v = BigInteger.ModPow(group.G, X, group.N);

        _b = privateB is null ? Srp6a.ToBig(RandomNumberGenerator.GetBytes(32)) : Srp6a.ToBig(privateB);
        PublicB = (K_Multiplier * _v + BigInteger.ModPow(group.G, _b, group.N)) % group.N;
    }

    /// <summary>
    /// Vérifie la preuve M1 du client pour sa clé publique A.
    /// Renvoie M2 si la preuve est bonne, sinon null.
    /// </summary>
    public byte[]? VerifyClient(byte[] publicA, byte[] clientM1)
    {
        var A = Srp6a.ToBig(publicA);
        if (A % _g.N == 0) return null; // contrôle de sécurité SRP-6a

        var B = PublicB;
        U = Srp6a.ToBig(Srp6a.H(_g.Hash, Srp6a.Pad(A, _g.NLength), Srp6a.Pad(B, _g.NLength)));
        PremasterS = BigInteger.ModPow(A * BigInteger.ModPow(_v, U, _g.N), _b, _g.N);
        var K = Srp6a.H(_g.Hash, Srp6a.ToBytes(PremasterS));

        var expectedM1 = Srp6a.ComputeM1(_g, _username, Salt, A, B, K);
        if (!CryptographicOperations.FixedTimeEquals(expectedM1, clientM1)) return null;

        SessionKey = K;
        return Srp6a.H(_g.Hash, Srp6a.ToBytes(A), clientM1, K);
    }
}

public static class Srp6a
{
    public static BigInteger ToBig(ReadOnlySpan<byte> bigEndianUnsigned) => new(bigEndianUnsigned, isUnsigned: true, isBigEndian: true);

    /// <summary>Représentation minimale big-endian (équivalent de BN_bn2bin).</summary>
    public static byte[] ToBytes(BigInteger v) => v.IsZero ? [] : v.ToByteArray(isUnsigned: true, isBigEndian: true);

    public static byte[] Pad(BigInteger v, int length)
    {
        var raw = ToBytes(v);
        if (raw.Length > length) throw new ArgumentException("Nombre plus long que N");
        var padded = new byte[length];
        raw.CopyTo(padded, length - raw.Length);
        return padded;
    }

    public static byte[] H(HashAlgorithmName alg, params byte[][] parts)
    {
        using var h = IncrementalHash.CreateHash(alg);
        foreach (var p in parts) h.AppendData(p);
        return h.GetHashAndReset();
    }

    public static byte[] ComputeM1(SrpGroup g, string username, byte[] salt, BigInteger A, BigInteger B, byte[] K)
    {
        var hN = H(g.Hash, ToBytes(g.N));
        var hG = H(g.Hash, ToBytes(g.G));
        for (var i = 0; i < hN.Length; i++) hN[i] ^= hG[i];
        return H(g.Hash, hN, H(g.Hash, Encoding.UTF8.GetBytes(username)), salt, ToBytes(A), ToBytes(B), K);
    }
}
