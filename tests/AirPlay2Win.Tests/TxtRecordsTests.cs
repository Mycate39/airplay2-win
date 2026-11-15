using AirPlay2Win.Core.AirPlay;
using AirPlay2Win.Core.Config;

namespace AirPlay2Win.Tests;

public class TxtRecordsTests
{
    [Fact]
    public void Features_par_defaut_identiques_a_shairport_sync()
    {
        Assert.Equal(0x0001C340401C4A00UL, AirPlayFeatures.Default);
        // Format mDNS : 32 bits bas d'abord (cf. commentaire de shairport.c).
        Assert.Equal("0x401C4A00,0x1C340", AirPlayFeatures.ToTxt(AirPlayFeatures.Default));
        // fex : base64 des 8 octets LE, sans '=' (valeur calculée avec Python : AEocQEDDAQA=)
        Assert.Equal("AEocQEDDAQA", AirPlayFeatures.ToFex(AirPlayFeatures.Default));
    }

    [Fact]
    public void Exemple_du_commentaire_shairport_sync()
    {
        // « if the features number is 0x1C340405F4A00, it will be given as features=0x405F4A00,0x1C340 »
        Assert.Equal("0x405F4A00,0x1C340", AirPlayFeatures.ToTxt(0x1C340405F4A00UL));
    }

    [Fact]
    public void Encodage_fil_DNS()
    {
        var wire = TxtRecords.EncodeWire([new("a", "1"), new("deviceid", "AA:BB")]);
        Assert.Equal(new byte[] { 3, (byte)'a', (byte)'=', (byte)'1', 14 }, wire[..5]);
        Assert.Equal(4 + 15, wire.Length);
    }

    [Fact]
    public void Txt_airplay_contient_les_cles_requises()
    {
        var id = ReceiverIdentity.Create([0x02, 0x11, 0x22, 0x33, 0x44, 0x55]);
        var txt = TxtRecords.AirPlay(id, new ReceiverSettings { Name = "Test" }, AirPlayFeatures.Default)
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        Assert.Equal("02:11:22:33:44:55", txt["deviceid"]);
        Assert.Equal("0x4", txt["flags"]);
        Assert.Equal(id.Pi.ToString(), txt["gid"]);
        Assert.Equal(64, txt["pk"].Length);
        Assert.Equal("1.1", txt["protovers"]);
        foreach (var k in new[] { "acl", "fex", "features", "igl", "gcgl", "model", "pi", "psi", "srcvers", "fv" })
            Assert.True(txt.ContainsKey(k), k);
    }

    [Fact]
    public void Identite_persistante()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ap2w-{Guid.NewGuid():N}.json");
        try
        {
            var a = ReceiverIdentity.LoadOrCreate(path);
            var b = ReceiverIdentity.LoadOrCreate(path);
            Assert.Equal(a.DeviceId, b.DeviceId);
            Assert.Equal(a.Pi, b.Pi);
            Assert.Equal(a.PublicKeyHex, b.PublicKeyHex);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Ed25519_cle_publique_RFC8032_test1()
    {
        // RFC 8032 §7.1, TEST 1
        var id = new ReceiverIdentity
        {
            DeviceId = "00:00:00:00:00:01", Pi = Guid.Empty, Psi = Guid.Empty,
            Ed25519Seed = Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60"),
        };
        Assert.Equal("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a", id.PublicKeyHex);
    }
}

public class SettingsStoreTests
{
    [Fact]
    public void Reglages_aller_retour()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ap2w-settings-{Guid.NewGuid():N}.json");
        try
        {
            var s = new AirPlay2Win.Core.Config.ReceiverSettings { Name = "Salon", OutputLatencyMs = 42, LocalGainPercent = 80, OutputDeviceId = "{abc}" };
            AirPlay2Win.Core.Config.SettingsStore.Save(s, path);
            var back = AirPlay2Win.Core.Config.SettingsStore.Load(path);
            Assert.Equal("Salon", back.Name);
            Assert.Equal(42, back.OutputLatencyMs);
            Assert.Equal(80, back.LocalGainPercent);
            Assert.Equal("{abc}", back.OutputDeviceId);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Fichier_absent_ou_corrompu_donne_les_valeurs_par_defaut()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ap2w-settings-{Guid.NewGuid():N}.json");
        Assert.Equal(7000, AirPlay2Win.Core.Config.SettingsStore.Load(path).RtspPort);
        File.WriteAllText(path, "{ pas du json");
        try { Assert.Equal(Environment.MachineName, AirPlay2Win.Core.Config.SettingsStore.Load(path).Name); }
        finally { File.Delete(path); }
    }
}
