using AirPlay2Win.Core.Plist;

namespace AirPlay2Win.Tests;

public class BinaryPlistTests
{
    /// <summary>
    /// Vecteur généré par l'implémentation de référence Python (plistlib, FMT_BINARY, sort_keys=True) :
    /// {'features':0x1C340401C4A00,'name':'Salon PC é','vol':-12.5,'ok':True,'no':False,
    ///  'data':b'\x01\x02\x03','arr':[1,300,70000,-5,'x'],'big':2**40}
    /// </summary>
    private const string PythonVectorHex =
        "62706c6973743030d80102030405060708090f10111213141553617272536269675464617461586665617475726573546e616d65526e6f526f6b53766f6ca50a0b0c0d0e100111012c120001117013fffffffffffffffb517813000001000000000043010203130001c340401c4a006a00530061006c006f006e002000500043002000e9080923c02900000000000008191d21262f34373a3e4446494e575962666f848586000000000000010100000000000000160000000000000000000000000000008f";

    [Fact]
    public void Lit_un_plist_produit_par_plistlib()
    {
        var root = BinaryPlist.Read(Convert.FromHexString(PythonVectorHex));
        var d = Assert.IsType<Dictionary<string, object?>>(root);

        Assert.Equal(0x1C340401C4A00L, d["features"]);
        Assert.Equal("Salon PC é", d["name"]);
        Assert.Equal(-12.5, d["vol"]);
        Assert.Equal(true, d["ok"]);
        Assert.Equal(false, d["no"]);
        Assert.Equal(new byte[] { 1, 2, 3 }, d["data"]);
        Assert.Equal(1L << 40, d["big"]);
        var arr = Assert.IsType<List<object?>>(d["arr"]);
        Assert.Equal(new object?[] { 1L, 300L, 70000L, -5L, "x" }, arr);
    }

    [Fact]
    public void Aller_retour_de_tous_les_types()
    {
        var date = new DateTime(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);
        var original = new Dictionary<string, object?>
        {
            ["vide"] = "",
            ["ascii"] = "bonjour",
            ["unicode"] = "Enceinte de l'été 🎵",
            ["long15"] = new string('a', 15),
            ["long300"] = new string('b', 300),
            ["zero"] = 0,
            ["u8"] = 255,
            ["u16"] = 65535,
            ["u32"] = 4294967295L,
            ["i64"] = long.MaxValue,
            ["neg"] = -1,
            ["ulongMax"] = ulong.MaxValue,
            ["reel"] = -144.0,
            ["vrai"] = true,
            ["faux"] = false,
            ["data"] = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray(),
            ["date"] = date,
            ["uid"] = new PlistUid(42),
            ["liste"] = new List<object?> { 1, "deux", new List<object?>(), new Dictionary<string, object?>() },
            ["imbrique"] = new Dictionary<string, object?> { ["a"] = new Dictionary<string, object?> { ["b"] = "c" } },
        };

        var bytes = BinaryPlist.Write(original);
        Assert.True(BinaryPlist.IsBinaryPlist(bytes));
        var back = Assert.IsType<Dictionary<string, object?>>(BinaryPlist.Read(bytes));

        Assert.Equal("", back["vide"]);
        Assert.Equal("bonjour", back["ascii"]);
        Assert.Equal("Enceinte de l'été 🎵", back["unicode"]);
        Assert.Equal(new string('a', 15), back["long15"]);
        Assert.Equal(new string('b', 300), back["long300"]);
        Assert.Equal(0L, back["zero"]);
        Assert.Equal(255L, back["u8"]);
        Assert.Equal(65535L, back["u16"]);
        Assert.Equal(4294967295L, back["u32"]);
        Assert.Equal(long.MaxValue, back["i64"]);
        Assert.Equal(-1L, back["neg"]);
        Assert.Equal(ulong.MaxValue, back["ulongMax"]);
        Assert.Equal(-144.0, back["reel"]);
        Assert.Equal(true, back["vrai"]);
        Assert.Equal(false, back["faux"]);
        Assert.Equal((byte[])original["data"]!, back["data"]);
        Assert.Equal(date, back["date"]);
        Assert.Equal(new PlistUid(42), back["uid"]);
        var liste = Assert.IsType<List<object?>>(back["liste"]);
        Assert.Equal(4, liste.Count);
        Assert.Equal("deux", liste[1]);
        var imb = Assert.IsType<Dictionary<string, object?>>(back["imbrique"]);
        Assert.Equal("c", ((Dictionary<string, object?>)imb["a"]!)["b"]);
    }

    [Fact]
    public void Plus_de_255_objets_utilise_des_references_sur_2_octets()
    {
        var list = Enumerable.Range(0, 600).Select(i => (object?)$"item{i}").ToList();
        var back = Assert.IsType<List<object?>>(BinaryPlist.Read(BinaryPlist.Write(list)));
        Assert.Equal(600, back.Count);
        Assert.Equal("item599", back[599]);
    }

    [Fact]
    public void Ordre_des_cles_conserve()
    {
        var d = new Dictionary<string, object?> { ["z"] = 1, ["a"] = 2, ["m"] = 3 };
        var back = (Dictionary<string, object?>)BinaryPlist.Read(BinaryPlist.Write(d))!;
        Assert.Equal(new[] { "z", "a", "m" }, back.Keys);
    }

    [Theory]
    [InlineData("")]
    [InlineData("6270")]
    [InlineData("62706c697374303000000000000000000000000000000000000000000000000000000000000000ff")]
    public void Donnees_invalides_levent_FormatException(string hex)
    {
        Assert.ThrowsAny<Exception>(() => BinaryPlist.Read(Convert.FromHexString(hex)));
    }
}
