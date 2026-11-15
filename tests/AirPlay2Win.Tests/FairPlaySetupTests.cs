using AirPlay2Win.Core.AirPlay;

namespace AirPlay2Win.Tests;

public class FairPlaySetupTests
{
    [Fact]
    public void Etape1_requete_reelle_iOS_mode_0()
    {
        // Requête capturée le 15/11/2026 (iPhone, AirPlay/1015.5.1)
        var req = Convert.FromHexString("46504c590301010000000004020000bb");
        var reply = FairPlaySetup.Respond(req, "test")!;
        Assert.Equal(142, reply.Length);
        Assert.Equal("FPLY"u8.ToArray(), reply[..4]);
        Assert.Equal(0x02, reply[6]); // séquence 2
        Assert.Equal(0x00, reply[13]); // mode renvoyé
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Etape1_chaque_mode_a_sa_reponse(byte mode)
    {
        var req = Convert.FromHexString("46504c590301010000000004020000bb");
        req[14] = mode;
        Assert.Equal(mode, FairPlaySetup.Respond(req, "test")![13]);
    }

    [Fact]
    public void Etape2_entete_plus_20_derniers_octets()
    {
        var req = new byte[164];
        "FPLY"u8.CopyTo(req);
        req[4] = 3; req[5] = 1; req[6] = 3;
        for (var i = 144; i < 164; i++) req[i] = (byte)i;
        var reply = FairPlaySetup.Respond(req, "test")!;
        Assert.Equal(32, reply.Length);
        Assert.Equal(Convert.FromHexString("46504c590301040000000014"), reply[..12]);
        Assert.Equal(req[144..], reply[12..]);
    }

    [Fact]
    public void Requete_inconnue_refusee()
    {
        Assert.Null(FairPlaySetup.Respond(new byte[16], "test"));
        var req = Convert.FromHexString("46504c590301010000000004020000bb");
        req[14] = 9;
        Assert.Null(FairPlaySetup.Respond(req, "test"));
    }
}
