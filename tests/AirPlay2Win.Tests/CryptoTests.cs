using System.Security.Cryptography;
using System.Text;
using AirPlay2Win.Core.Crypto;

namespace AirPlay2Win.Tests;

public class CryptoTests
{
    private static readonly Dictionary<string, string> V = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Vectors", "homekit_pairing.txt"))
        .Where(l => l.Length > 0 && !l.StartsWith('#'))
        .Select(l => l.Split(' ', 2))
        .ToDictionary(p => p[0], p => p[1].Trim());

    private static byte[] Hex(string s) => Convert.FromHexString(s.Replace(" ", ""));

    // ─────────────── SRP : RFC 5054 annexe B (1024 bits, SHA-1) ───────────────

    [Fact]
    public void Srp_RFC5054_annexe_B()
    {
        var srp = new Srp6aServer(SrpGroup.Rfc5054Test1024, "alice", "password123",
            salt: Hex("BEB25379 D1A8581E B5A72767 3A2441EE"),
            privateB: Hex("E487CB59 D31AC550 471E81F0 0F6928E0 1DDA08E9 74A004F4 9E61F5D1 05284D20"));

        Assert.Equal(Hex("7556AA04 5AEF2CDD 07ABAF0F 665C3E81 8913186F"), Srp6a.ToBytes(srp.K_Multiplier));
        Assert.Equal(Hex("94B7555A ABE9127C C58CCF49 93DB6CF8 4D16C124"), Srp6a.ToBytes(srp.X));
        Assert.Equal(Hex("7E273DE8 696FFC4F 4E337D05 B4B375BE B0DDE156 9E8FA00A 9886D812 9BADA1F1 822223CA 1A605B53 0E379BA4 729FDC59 F105B478 7E5186F5 C671085A 1447B52A 48CF1970 B4FB6F84 00BBF4CE BFBB1681 52E08AB5 EA53D15C 1AFF87B2 B9DA6E04 E058AD51 CC72BFC9 033B564E 26480D78 E955A5E2 9E7AB245 DB2BE315 E2099AFB"),
            Srp6a.ToBytes(srp.Verifier));
        Assert.Equal(Hex("BD0C6151 2C692C0C B6D041FA 01BB152D 4916A1E7 7AF46AE1 05393011 BAF38964 DC46A067 0DD125B9 5A981652 236F99D9 B681CBF8 7837EC99 6C6DA044 53728610 D0C6DDB5 8B318885 D7D82C7F 8DEB75CE 7BD4FBAA 37089E6F 9C6059F3 88838E7A 00030B33 1EB76840 910440B1 B27AAEAE EB4012B7 D7665238 A8E3FB00 4B117B58"),
            srp.PublicBBytes);

        var A = Hex("61D5E490 F6F1B795 47B0704C 436F523D D0E560F0 C64115BB 72557EC4 4352E890 3211C046 92272D8B 2D1A5358 A2CF1B6E 0BFCF99F 921530EC 8E393561 79EAE45E 42BA92AE ACED8251 71E1E8B9 AF6D9C03 E1327F44 BE087EF0 6530E69F 66615261 EEF54073 CA11CF58 58F0EDFD FE15EFEA B349EF5D 76988A36 72FAC47B 0769447B");
        // Une preuve fausse est refusée, mais u et S sont calculés : on vérifie ces valeurs.
        Assert.Null(srp.VerifyClient(A, new byte[20]));
        Assert.Equal(Hex("CE38B959 3487DA98 554ED47D 70A7AE5F 462EF019"), Srp6a.ToBytes(srp.U));
        Assert.Equal(Hex("B0DC82BA BCF30674 AE450C02 87745E79 90A3381F 63B387AA F271A10D 233861E3 59B48220 F7C4693C 9AE12B0A 6F67809F 0876E2D0 13800D6C 41BB59B6 D5979B5C 00A172B4 A2A5903A 0BDCAF8A 709585EB 2AFAFA8F 3499B200 210DCC1F 10EB3394 3CD67FC8 8A2F39A4 BE5BEC4E C0A3212D C346D7E4 74B29EDE 8A469FFE CA686E5A"),
            Srp6a.ToBytes(srp.PremasterS));
        Assert.Null(srp.SessionKey);
    }

    // ─────────────── SRP HomeKit (3072, SHA-512, « Pair-Setup » / 3939) ───────────────

    [Fact]
    public void Srp_HomeKit_transcript_complet_contre_Python()
    {
        var srp = new Srp6aServer(SrpGroup.HomeKit3072, "Pair-Setup", "3939", Hex(V["SALT"]), Hex(V["PRIV_B"]));
        Assert.Equal(Hex(V["PUB_B"]), srp.PublicBBytes);

        var m2 = srp.VerifyClient(Hex(V["PUB_A"]), Hex(V["M1"]));
        Assert.NotNull(m2);
        Assert.Equal(Hex(V["M2"]), m2);
        Assert.Equal(Hex(V["K"]), srp.SessionKey);
    }

    [Fact]
    public void Srp_HomeKit_mauvais_PIN_refuse()
    {
        var srp = new Srp6aServer(SrpGroup.HomeKit3072, "Pair-Setup", "0000", Hex(V["SALT"]), Hex(V["PRIV_B"]));
        Assert.Null(srp.VerifyClient(Hex(V["PUB_A"]), Hex(V["M1"])));
        Assert.Null(srp.SessionKey);
    }

    [Fact]
    public void Srp_refuse_A_multiple_de_N()
    {
        var srp = new Srp6aServer(SrpGroup.HomeKit3072, "Pair-Setup", "3939");
        Assert.Null(srp.VerifyClient(Srp6a.ToBytes(SrpGroup.HomeKit3072.N), new byte[64]));
        Assert.Null(srp.VerifyClient([0], new byte[64]));
    }

    // ─────────────── HKDF / ChaCha20-Poly1305 ───────────────

    [Fact]
    public void Hkdf_cles_du_canal_de_controle_contre_Python()
    {
        var k = Hex(V["K"]);
        Assert.Equal(Hex(V["CTRL_WRITE"]), Hkdf512.Derive(k, "Control-Salt", "Control-Write-Encryption-Key"));
        Assert.Equal(Hex(V["CTRL_READ"]), Hkdf512.Derive(k, "Control-Salt", "Control-Read-Encryption-Key"));
    }

    [Fact]
    public void ChaCha20Poly1305_RFC8439_2_8_2()
    {
        var key = Hex("808182838485868788898a8b8c8d8e8f909192939495969798999a9b9c9d9e9f");
        var nonce = Hex("070000004041424344454647");
        var aad = Hex("50515253c0c1c2c3c4c5c6c7");
        var plain = Encoding.ASCII.GetBytes("Ladies and Gentlemen of the class of '99: If I could offer you only one tip for the future, sunscreen would be it.");
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using var c = new ChaCha20Poly1305(key);
        c.Encrypt(nonce, plain, cipher, tag, aad);
        Assert.Equal(Hex("d31a8d34648e60db7b86afbc53ef7ec2a4aded51296e08fea9e2b5a736ee62d63dbea45e8ca9671282fafb69da92728b1a71de0a9e060b2905d6a5b67ecd3b3692ddbd7f2d778b8c9803aee328091b58fab324e4fad675945585808b4831d7bc3ff4def08e4b7a9de576d26586cec64b6116"), cipher);
        Assert.Equal(Hex("1ae10b594f09e26a7e902ecbd0600691"), tag);
    }

    [Fact]
    public void HapCipher_dechiffre_les_trames_de_Python_octet_par_octet()
    {
        using var cipher = HapCipher.ForControlChannel(Hex(V["K"]));
        var frames = Hex(V["FRAMES"]);
        var plain = new List<byte>();
        foreach (var b in frames) plain.AddRange(cipher.Decrypt([b])); // pire cas : un octet à la fois
        Assert.Equal(0, cipher.PendingBytes);

        var expected1 = Encoding.ASCII.GetBytes("SETUP rtsp://192.168.1.163/123 RTSP/1.0\r\nCSeq: 5\r\nContent-Length: 0\r\n\r\n");
        var expected2 = Enumerable.Range(0, 1500).Select(i => (byte)(i % 251)).ToArray();
        Assert.Equal(expected1.Concat(expected2).ToArray(), plain.ToArray());
    }

    [Fact]
    public void HapCipher_chiffre_comme_Python()
    {
        using var cipher = HapCipher.ForControlChannel(Hex(V["K"]));
        cipher.Decrypt(Hex(V["FRAMES"])); // les compteurs sont indépendants par sens
        var reply = cipher.Encrypt(Encoding.ASCII.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 5\r\nContent-Length: 0\r\n\r\n"));
        Assert.Equal(Hex(V["REPLY"]), reply);
    }

    [Fact]
    public void HapCipher_tag_altere_rejete()
    {
        using var cipher = HapCipher.ForControlChannel(Hex(V["K"]));
        var frames = Hex(V["FRAMES"]);
        frames[10] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => cipher.Decrypt(frames));
    }

    [Fact]
    public void HapCipher_aller_retour_entre_deux_extremites()
    {
        var secret = RandomNumberGenerator.GetBytes(64);
        using var receiver = HapCipher.ForControlChannel(secret);
        // L'émetteur chiffre avec Control-Write et déchiffre avec Control-Read.
        using var sender = new HapCipher(
            Hkdf512.Derive(secret, "Control-Salt", "Control-Write-Encryption-Key"),
            Hkdf512.Derive(secret, "Control-Salt", "Control-Read-Encryption-Key"));
        var msg = RandomNumberGenerator.GetBytes(5000);
        Assert.Equal(msg, receiver.Decrypt(sender.Encrypt(msg)));
        Assert.Equal(msg, sender.Decrypt(receiver.Encrypt(msg)));
    }

    // ─────────────── TLV8 ───────────────

    [Fact]
    public void Tlv8_fragmente_et_recolle_les_valeurs_longues()
    {
        var pk = Enumerable.Range(0, 384).Select(i => (byte)i).ToArray();
        var encoded = new Tlv8().Add(TlvType.State, 2).Add(TlvType.Salt, new byte[16]).Add(TlvType.PublicKey, pk).Encode();
        Assert.Equal(3 + 18 + (2 + 255) + (2 + 129), encoded.Length);
        Assert.Equal(TlvType.PublicKey, encoded[21]);
        Assert.Equal(255, encoded[22]);

        var back = Tlv8.Decode(encoded);
        Assert.Equal((byte)2, back.GetByte(TlvType.State));
        Assert.Equal(pk, back.Get(TlvType.PublicKey));
        Assert.Equal(16, back.Get(TlvType.Salt)!.Length);
    }

    [Fact]
    public void Tlv8_M1_transient_de_iOS()
    {
        // M1 typique : Method=0, State=1, Flags=0x10 (transient)
        var m1 = Hex("000100060101130110");
        var t = Tlv8.Decode(m1);
        Assert.Equal((byte)0, t.GetByte(TlvType.Method));
        Assert.Equal((byte)1, t.GetByte(TlvType.State));
        Assert.Equal((byte)0x10, t.GetByte(TlvType.Flags));
    }

    [Fact]
    public void Tlv8_tronque_rejete()
    {
        Assert.Throws<FormatException>(() => Tlv8.Decode(Hex("0605")));
        Assert.Throws<FormatException>(() => Tlv8.Decode(Hex("06")));
    }
}
