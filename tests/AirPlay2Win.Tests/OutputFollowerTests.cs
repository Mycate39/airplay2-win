using AirPlay2Win.Core.Audio;

namespace AirPlay2Win.Tests;

public class OutputFollowerTests
{
    private sealed class FakeOutput(string id, double latency) : IAudioOutput
    {
        public string DeviceId => id;
        public bool Failed { get; set; }
        public double ExtraLatencyMs { get; set; } = latency;
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private string? _wanted = "A";
    private readonly List<FakeOutput> _opened = new();
    private int _switches;

    private OutputFollower Create() => new("t", () => _wanted ?? throw new InvalidOperationException("aucune sortie"),
        (id, latency) =>
        {
            Assert.All(_opened, o => Assert.True(o.Disposed)); // jamais deux sorties sur la même source
            var o = new FakeOutput(id, latency);
            _opened.Add(o);
            return o;
        }, () => _switches++, 20);

    [Fact]
    public void Suit_le_changement_de_sortie_puis_le_retour_en_gardant_la_latence()
    {
        using var f = Create();
        f.Check();
        Assert.Single(_opened); // rien n'a changé
        f.ExtraLatencyMs = 35;
        _wanted = "B"; f.Check(); f.Check();
        _wanted = "A"; f.Check();
        Assert.Equal(new[] { "A", "B", "A" }, _opened.Select(o => o.DeviceId));
        Assert.Equal(35, _opened[^1].ExtraLatencyMs);
        Assert.Equal(2, _switches);
    }

    [Fact]
    public void Rouvre_la_meme_sortie_si_elle_est_tombee()
    {
        using var f = Create();
        _opened[0].Failed = true;
        f.Check();
        Assert.Equal(2, _opened.Count);
        Assert.False(_opened[1].Disposed);
    }

    [Fact]
    public void Aucune_sortie_disponible_puis_reprise()
    {
        using var f = Create();
        _opened[0].Failed = true;
        _wanted = null; f.Check(); f.Check();
        Assert.Single(_opened);
        _wanted = "B"; f.Check();
        Assert.Equal("B", _opened[^1].DeviceId);
    }

    [Fact]
    public void Apres_Dispose_plus_aucune_ouverture()
    {
        var f = Create();
        f.Dispose();
        _wanted = "B"; f.Check();
        Assert.Single(_opened);
        Assert.True(_opened[0].Disposed);
    }
}
