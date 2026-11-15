using System.Net;
using System.Text;
using AirPlay2Win.Core.AirPlay;
using AirPlay2Win.Core.Config;
using AirPlay2Win.Core.Network;
using AirPlay2Win.Core.Plist;
using AirPlay2Win.Core.Rtsp;

namespace AirPlay2Win.Tests;

public class RtspTests
{
    [Fact]
    public void Requete_complete_avec_corps()
    {
        var p = new RtspParser();
        p.Feed(Encoding.ASCII.GetBytes("GET /info RTSP/1.0\r\nCSeq: 3\r\nContent-Length: 4\r\nUser-Agent: AirPlay/800.4\r\n\r\nabcd"));
        var r = p.TryParse()!;
        Assert.Equal("GET", r.Method);
        Assert.Equal("/info", r.Path);
        Assert.Equal("RTSP/1.0", r.Protocol);
        Assert.Equal("3", r.Header("cseq"));
        Assert.Equal("abcd"u8.ToArray(), r.Body);
        Assert.Equal(0, p.Buffered);
    }

    [Fact]
    public void Requete_fragmentee_puis_deux_requetes_collees()
    {
        var p = new RtspParser();
        var raw = Encoding.ASCII.GetBytes("POST /feedback RTSP/1.0\r\nCSeq: 1\r\n\r\nOPTIONS * RTSP/1.0\r\nCSeq: 2\r\n\r\n");
        p.Feed(raw.AsSpan(0, 10));
        Assert.Null(p.TryParse());
        p.Feed(raw.AsSpan(10));
        Assert.Equal("/feedback", p.TryParse()!.Path);
        Assert.Equal("OPTIONS", p.TryParse()!.Method);
        Assert.Null(p.TryParse());
    }

    [Fact]
    public void Corps_incomplet_attend_la_suite()
    {
        var p = new RtspParser();
        p.Feed(Encoding.ASCII.GetBytes("SETUP rtsp://x/1 RTSP/1.0\r\nContent-Length: 5\r\n\r\nab"));
        Assert.Null(p.TryParse());
        p.Feed("cde"u8);
        Assert.Equal(5, p.TryParse()!.Body.Length);
    }

    [Fact]
    public void Content_length_invalide()
    {
        var p = new RtspParser();
        p.Feed(Encoding.ASCII.GetBytes("GET / RTSP/1.0\r\nContent-Length: -1\r\n\r\n"));
        Assert.Throws<FormatException>(() => p.TryParse());
    }

    [Fact]
    public void Reponse_serialisee()
    {
        var r = RtspResponse.Ok();
        r.Headers["CSeq"] = "7";
        var text = Encoding.ASCII.GetString(r.Serialize("RTSP/1.0"));
        Assert.Equal("RTSP/1.0 200 OK\r\nCSeq: 7\r\nContent-Length: 0\r\n\r\n", text);
    }

    [Fact]
    public async Task Info_contient_les_cles_attendues()
    {
        var id = ReceiverIdentity.Create([0x02, 1, 2, 3, 4, 5]);
        var iface = new SelectedInterface("test", "test", 1, IPAddress.Loopback, [], new byte[6]);
        await using var rx = new AirPlayReceiver(new ReceiverSettings { Name = "Salon" }, id, iface);
        var info = rx.BuildInfo(null);

        var back = (Dictionary<string, object?>)BinaryPlist.Read(BinaryPlist.Write(info))!;
        Assert.Equal((long)AirPlayFeatures.Default, back["features"]);
        Assert.Equal("Salon", back["name"]);
        Assert.Equal(id.DeviceId, back["deviceID"]);
        Assert.Equal(32, ((byte[])back["pk"]!).Length);
        Assert.Equal(4L, back["statusFlags"]);
        Assert.IsType<byte[]>(back["txtAirPlay"]);
    }
}
