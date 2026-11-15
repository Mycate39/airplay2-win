using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using AirPlay2Win.Core.AirPlay;
using AirPlay2Win.Core.Config;
using AirPlay2Win.Core.Crypto;
using AirPlay2Win.Core.Network;
using AirPlay2Win.Core.Plist;

namespace AirPlay2Win.Tests;

/// <summary>
/// Émetteur simulé (côté iPhone) contre le vrai serveur sur la boucle locale :
/// pair-setup transient complet, puis SETUP chiffré, puis connexion au canal d'événements.
/// </summary>
public class PairingIntegrationTests
{
    [Fact]
    public async Task Appairage_transient_puis_SETUP_chiffre()
    {
        var settings = new ReceiverSettings { Name = "Test", RtspPort = 17000, DynamicPortFirst = 17001, DynamicPortLast = 17010 };
        var iface = new SelectedInterface("lo", "loopback", 1, IPAddress.Loopback, [], new byte[6]);
        await using var rx = new AirPlayReceiver(settings, ReceiverIdentity.Create([2, 0, 0, 0, 0, 1]), iface);
        await rx.StartAsync(advertise: false);

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, 17000);
        var stream = tcp.GetStream();
        var cseq = 0;

        async Task<(int Status, Dictionary<string, string> Headers, byte[] Body)> Send(string method, string path, byte[] body, string contentType, HapCipher? cipher = null)
        {
            var head = $"{method} {path} RTSP/1.0\r\nCSeq: {++cseq}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nX-Apple-HKP: 4\r\n\r\n";
            var bytes = Encoding.ASCII.GetBytes(head).Concat(body).ToArray();
            await stream.WriteAsync(cipher is null ? bytes : cipher.Encrypt(bytes));
            return await ReadResponse(stream, cipher);
        }

        // ── M1 → M2
        var m1 = new Tlv8().Add(TlvType.Method, 0).Add(TlvType.State, 1).Add(TlvType.Flags, 0x10).Encode();
        var r = await Send("POST", "/pair-setup", m1, "application/octet-stream");
        Assert.Equal(200, r.Status);
        var m2 = Tlv8.Decode(r.Body);
        Assert.Equal((byte)2, m2.GetByte(TlvType.State));
        var salt = m2.Get(TlvType.Salt)!;
        var B = Srp6a.ToBig(m2.Get(TlvType.PublicKey)!);

        // ── calcul côté client (formules csrp)
        var g = SrpGroup.HomeKit3072;
        var a = Srp6a.ToBig(RandomNumberGenerator.GetBytes(32));
        var A = BigInteger.ModPow(g.G, a, g.N);
        var k = Srp6a.ToBig(Srp6a.H(g.Hash, Srp6a.Pad(g.N, g.NLength), Srp6a.Pad(g.G, g.NLength)));
        var x = Srp6a.ToBig(Srp6a.H(g.Hash, salt, Srp6a.H(g.Hash, "Pair-Setup:3939"u8.ToArray())));
        var u = Srp6a.ToBig(Srp6a.H(g.Hash, Srp6a.Pad(A, g.NLength), Srp6a.Pad(B, g.NLength)));
        var baseVal = ((B - k * BigInteger.ModPow(g.G, x, g.N)) % g.N + g.N) % g.N;
        var S = BigInteger.ModPow(baseVal, a + u * x, g.N);
        var K = Srp6a.H(g.Hash, Srp6a.ToBytes(S));
        var proof = Srp6a.ComputeM1(g, "Pair-Setup", salt, A, B, K);

        // ── M3 → M4 (en clair)
        var m3 = new Tlv8().Add(TlvType.State, 3).Add(TlvType.PublicKey, Srp6a.ToBytes(A)).Add(TlvType.Proof, proof).Encode();
        r = await Send("POST", "/pair-setup", m3, "application/octet-stream");
        var m4 = Tlv8.Decode(r.Body);
        Assert.Null(m4.GetByte(TlvType.Error));
        Assert.Equal((byte)4, m4.GetByte(TlvType.State));
        Assert.Equal(Srp6a.H(g.Hash, Srp6a.ToBytes(A), proof, K), m4.Get(TlvType.Proof));

        // ── à partir d'ici tout est chiffré
        using var client = new HapCipher(
            Hkdf512.Derive(K, "Control-Salt", "Control-Write-Encryption-Key"),
            Hkdf512.Derive(K, "Control-Salt", "Control-Read-Encryption-Key"));

        var setup1 = BinaryPlist.Write(new Dictionary<string, object?>
        {
            ["timingProtocol"] = "PTP",
            ["groupUUID"] = Guid.NewGuid().ToString().ToUpperInvariant(),
            ["groupContainsGroupLeader"] = false,
            ["name"] = "iPhone de test",
            ["timingPeerInfo"] = new Dictionary<string, object?> { ["Addresses"] = new List<object?> { "127.0.0.1" }, ["ID"] = "127.0.0.1" },
        });
        r = await Send("SETUP", "rtsp://127.0.0.1/1", setup1, "application/x-apple-binary-plist", client);
        Assert.Equal(200, r.Status);
        var resp = Assert.IsType<Dictionary<string, object?>>(BinaryPlist.Read(r.Body));
        var eventPort = (int)(long)resp["eventPort"]!;
        Assert.InRange(eventPort, 17001, 17010);
        Assert.Equal(0L, resp["timingPort"]);
        Assert.Contains("127.0.0.1", ((List<object?>)((Dictionary<string, object?>)resp["timingPeerInfo"]!)["Addresses"]!));

        // le canal d'événements accepte la connexion
        using var ev = new TcpClient();
        await ev.ConnectAsync(IPAddress.Loopback, eventPort);
        Assert.True(ev.Connected);

        // une requête chiffrée de plus pour vérifier les compteurs de nonce
        r = await Send("SET_PARAMETER", "rtsp://127.0.0.1/1", "volume: -20.000000\r\n"u8.ToArray(), "text/parameters", client);
        Assert.Equal(200, r.Status);
    }

    [Fact]
    public async Task Mauvaise_preuve_renvoie_erreur_authentification()
    {
        var settings = new ReceiverSettings { Name = "Test", RtspPort = 17020, DynamicPortFirst = 17021, DynamicPortLast = 17030 };
        var iface = new SelectedInterface("lo", "loopback", 1, IPAddress.Loopback, [], new byte[6]);
        await using var rx = new AirPlayReceiver(settings, ReceiverIdentity.Create([2, 0, 0, 0, 0, 2]), iface);
        await rx.StartAsync(advertise: false);

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, 17020);
        var stream = tcp.GetStream();
        async Task<byte[]> Post(byte[] body)
        {
            var head = $"POST /pair-setup RTSP/1.0\r\nCSeq: 1\r\nContent-Length: {body.Length}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head).Concat(body).ToArray());
            return (await ReadResponse(stream, null)).Body;
        }

        await Post(new Tlv8().Add(TlvType.Method, 0).Add(TlvType.State, 1).Add(TlvType.Flags, 0x10).Encode());
        var m4 = Tlv8.Decode(await Post(new Tlv8().Add(TlvType.State, 3).Add(TlvType.PublicKey, new byte[384]).Add(TlvType.Proof, new byte[64]).Encode()));
        Assert.Equal((byte)4, m4.GetByte(TlvType.State));
        Assert.Equal(TlvError.Authentication, m4.GetByte(TlvType.Error));
    }

    private static async Task<(int Status, Dictionary<string, string> Headers, byte[] Body)> ReadResponse(NetworkStream stream, HapCipher? cipher)
    {
        var plain = new List<byte>();
        var buf = new byte[8192];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var text = Encoding.ASCII.GetString(plain.ToArray());
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end >= 0)
            {
                var lines = text[..end].Split("\r\n");
                var headers = lines.Skip(1).Select(l => l.Split(": ", 2)).ToDictionary(p => p[0], p => p[1], StringComparer.OrdinalIgnoreCase);
                var len = int.Parse(headers["Content-Length"]);
                if (plain.Count >= end + 4 + len)
                    return (int.Parse(lines[0].Split(' ')[1]), headers, plain.GetRange(end + 4, len).ToArray());
            }
            var n = await stream.ReadAsync(buf, cts.Token);
            if (n == 0) throw new IOException("Connexion fermée");
            plain.AddRange(cipher is null ? buf[..n] : cipher.Decrypt(buf.AsSpan(0, n)));
        }
    }
}
