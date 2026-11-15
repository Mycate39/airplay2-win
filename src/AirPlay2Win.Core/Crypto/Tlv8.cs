namespace AirPlay2Win.Core.Crypto;

/// <summary>Types TLV8 utilisés par l'appairage HomeKit (cf. pair_ap/pair-tlv.h).</summary>
public static class TlvType
{
    public const byte Method = 0;
    public const byte Identifier = 1;
    public const byte Salt = 2;
    public const byte PublicKey = 3;
    public const byte Proof = 4;
    public const byte EncryptedData = 5;
    public const byte State = 6;
    public const byte Error = 7;
    public const byte RetryDelay = 8;
    public const byte Certificate = 9;
    public const byte Signature = 10;
    public const byte Permissions = 11;
    public const byte FragmentData = 13;
    public const byte FragmentLast = 14;
    public const byte Flags = 19;
    public const byte Separator = 0xFF;
}

public static class TlvError
{
    public const byte Unknown = 1;
    public const byte Authentication = 2;
    public const byte Backoff = 3;
    public const byte MaxPeers = 4;
    public const byte MaxTries = 5;
    public const byte Unavailable = 6;
    public const byte Busy = 7;
}

/// <summary>
/// TLV8 : [type 1 octet][longueur 1 octet][valeur]. Une valeur de plus de 255 octets est découpée
/// en fragments consécutifs du même type, à recoller à la lecture.
/// </summary>
public sealed class Tlv8
{
    private readonly List<(byte Type, byte[] Value)> _items = new();

    public IReadOnlyList<(byte Type, byte[] Value)> Items => _items;

    public Tlv8 Add(byte type, ReadOnlySpan<byte> value)
    {
        _items.Add((type, value.ToArray()));
        return this;
    }

    public Tlv8 Add(byte type, byte value) => Add(type, [value]);

    public byte[]? Get(byte type)
    {
        foreach (var (t, v) in _items) if (t == type) return v;
        return null;
    }

    public byte? GetByte(byte type) => Get(type) is { Length: 1 } v ? v[0] : null;

    public byte[] Encode()
    {
        using var ms = new MemoryStream();
        foreach (var (type, value) in _items)
        {
            if (value.Length == 0)
            {
                ms.WriteByte(type);
                ms.WriteByte(0);
                continue;
            }
            for (var off = 0; off < value.Length; off += 255)
            {
                var len = Math.Min(255, value.Length - off);
                ms.WriteByte(type);
                ms.WriteByte((byte)len);
                ms.Write(value, off, len);
            }
        }
        return ms.ToArray();
    }

    public static Tlv8 Decode(ReadOnlySpan<byte> data)
    {
        var tlv = new Tlv8();
        var i = 0;
        byte? lastType = null;
        var lastWasFull = false;
        while (i < data.Length)
        {
            if (i + 2 > data.Length) throw new FormatException("TLV8 tronqué (en-tête)");
            var type = data[i];
            int len = data[i + 1];
            if (i + 2 + len > data.Length) throw new FormatException("TLV8 tronqué (valeur)");
            var value = data.Slice(i + 2, len);

            // Fragment suivant d'une valeur > 255 octets : on recolle au précédent.
            if (lastType == type && lastWasFull)
            {
                var prev = tlv._items[^1];
                tlv._items[^1] = (type, [.. prev.Value, .. value]);
            }
            else
            {
                tlv._items.Add((type, value.ToArray()));
            }
            lastType = type;
            lastWasFull = len == 255;
            i += 2 + len;
        }
        return tlv;
    }

    public override string ToString() =>
        string.Join(", ", _items.Select(it => $"{Name(it.Type)}[{it.Value.Length}]" + (it.Value.Length == 1 ? $"={it.Value[0]}" : "")));

    private static string Name(byte t) => t switch
    {
        TlvType.Method => "Method",
        TlvType.Identifier => "Identifier",
        TlvType.Salt => "Salt",
        TlvType.PublicKey => "PublicKey",
        TlvType.Proof => "Proof",
        TlvType.EncryptedData => "EncryptedData",
        TlvType.State => "State",
        TlvType.Error => "Error",
        TlvType.Signature => "Signature",
        TlvType.Flags => "Flags",
        _ => $"Type{t}",
    };
}
