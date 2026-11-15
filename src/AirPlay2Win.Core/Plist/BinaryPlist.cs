using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace AirPlay2Win.Core.Plist;

/// <summary>Référence d'objet (type UID 0x8n, utilisé par NSKeyedArchiver).</summary>
public readonly record struct PlistUid(ulong Value);

/// <summary>
/// Lecture/écriture du format « bplist00 » d'Apple.
/// Modèle objet .NET :
///   dict → Dictionary&lt;string, object?&gt; (ordre d'insertion conservé), array → List&lt;object?&gt;,
///   string, bool, long (ou ulong si &gt; long.MaxValue), double, byte[], DateTime (UTC), PlistUid, null.
/// </summary>
public static class BinaryPlist
{
    private static readonly byte[] Magic = "bplist00"u8.ToArray();
    private static readonly DateTime AppleEpoch = new(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static bool IsBinaryPlist(ReadOnlySpan<byte> data) => data.Length >= 40 && data[..8].SequenceEqual(Magic);

    // ───────────────────────────── Écriture ─────────────────────────────

    public static byte[] Write(object? root)
    {
        // 1) Aplatir l'arbre en liste d'objets (les chaînes identiques sont dédupliquées).
        var objects = new List<object?>();
        var stringIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        int Flatten(object? o)
        {
            if (o is string s)
            {
                if (stringIndex.TryGetValue(s, out var existing)) return existing;
                stringIndex[s] = objects.Count;
            }
            var index = objects.Count;
            objects.Add(o);
            switch (o)
            {
                case IDictionary<string, object?> dict:
                {
                    var keys = dict.Keys.Select(k => Flatten(k)).ToArray();
                    var values = dict.Values.Select(Flatten).ToArray();
                    objects[index] = new FlatDict(keys, values);
                    break;
                }
                case IList<object?> list:
                    objects[index] = new FlatArray(list.Select(Flatten).ToArray());
                    break;
            }
            return index;
        }
        var top = Flatten(root);

        int refSize = objects.Count < 256 ? 1 : objects.Count < 65536 ? 2 : 4;

        // 2) Sérialiser chaque objet.
        using var ms = new MemoryStream();
        ms.Write(Magic);
        var offsets = new long[objects.Count];
        for (var i = 0; i < objects.Count; i++)
        {
            offsets[i] = ms.Position;
            WriteObject(ms, objects[i], refSize);
        }

        // 3) Table des offsets + trailer.
        var offsetTableOffset = ms.Position;
        int offsetSize = offsetTableOffset < 256 ? 1 : offsetTableOffset < 65536 ? 2 : offsetTableOffset <= uint.MaxValue ? 4 : 8;
        foreach (var off in offsets) WriteSized(ms, (ulong)off, offsetSize);

        Span<byte> trailer = stackalloc byte[32];
        trailer.Clear();
        trailer[6] = (byte)offsetSize;
        trailer[7] = (byte)refSize;
        BinaryPrimitives.WriteUInt64BigEndian(trailer[8..], (ulong)objects.Count);
        BinaryPrimitives.WriteUInt64BigEndian(trailer[16..], (ulong)top);
        BinaryPrimitives.WriteUInt64BigEndian(trailer[24..], (ulong)offsetTableOffset);
        ms.Write(trailer);
        return ms.ToArray();
    }

    private sealed record FlatDict(int[] Keys, int[] Values);
    private sealed record FlatArray(int[] Items);

    private static void WriteObject(Stream s, object? o, int refSize)
    {
        switch (o)
        {
            case null: s.WriteByte(0x00); break;
            case bool b: s.WriteByte(b ? (byte)0x09 : (byte)0x08); break;
            case byte or sbyte or short or ushort or int or uint or long:
                WriteInt(s, Convert.ToInt64(o, CultureInfo.InvariantCulture));
                break;
            case ulong ul:
                if (ul <= long.MaxValue) WriteInt(s, (long)ul);
                else
                {
                    // entier 128 bits : 8 octets de poids fort nuls puis la valeur
                    s.WriteByte(0x14);
                    Span<byte> b16 = stackalloc byte[16];
                    b16.Clear();
                    BinaryPrimitives.WriteUInt64BigEndian(b16[8..], ul);
                    s.Write(b16);
                }
                break;
            case float f: WriteReal(s, f); break;
            case double d: WriteReal(s, d); break;
            case DateTime dt:
            {
                s.WriteByte(0x33);
                Span<byte> b8 = stackalloc byte[8];
                BinaryPrimitives.WriteDoubleBigEndian(b8, (dt.ToUniversalTime() - AppleEpoch).TotalSeconds);
                s.Write(b8);
                break;
            }
            case byte[] data:
                WriteMarker(s, 0x40, data.Length);
                s.Write(data);
                break;
            case string str:
                if (str.All(c => c < 0x80))
                {
                    WriteMarker(s, 0x50, str.Length);
                    s.Write(Encoding.ASCII.GetBytes(str));
                }
                else
                {
                    WriteMarker(s, 0x60, str.Length); // nombre d'unités UTF-16
                    s.Write(Encoding.BigEndianUnicode.GetBytes(str));
                }
                break;
            case PlistUid uid:
            {
                var len = uid.Value <= 0xFF ? 1 : uid.Value <= 0xFFFF ? 2 : uid.Value <= 0xFFFFFFFF ? 4 : 8;
                s.WriteByte((byte)(0x80 | (len - 1)));
                WriteSized(s, uid.Value, len);
                break;
            }
            case FlatArray arr:
                WriteMarker(s, 0xA0, arr.Items.Length);
                foreach (var r in arr.Items) WriteSized(s, (ulong)r, refSize);
                break;
            case FlatDict dict:
                WriteMarker(s, 0xD0, dict.Keys.Length);
                foreach (var r in dict.Keys) WriteSized(s, (ulong)r, refSize);
                foreach (var r in dict.Values) WriteSized(s, (ulong)r, refSize);
                break;
            default:
                throw new NotSupportedException($"Type non supporté dans un plist : {o.GetType()}");
        }
    }

    private static void WriteInt(Stream s, long v)
    {
        if (v >= 0 && v <= 0xFF) { s.WriteByte(0x10); s.WriteByte((byte)v); }
        else if (v >= 0 && v <= 0xFFFF) { s.WriteByte(0x11); WriteSized(s, (ulong)v, 2); }
        else if (v >= 0 && v <= 0xFFFFFFFF) { s.WriteByte(0x12); WriteSized(s, (ulong)v, 4); }
        else { s.WriteByte(0x13); WriteSized(s, (ulong)v, 8); } // négatifs : toujours sur 8 octets
    }

    private static void WriteReal(Stream s, double d)
    {
        s.WriteByte(0x23);
        Span<byte> b8 = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(b8, d);
        s.Write(b8);
    }

    private static void WriteMarker(Stream s, byte type, int count)
    {
        if (count < 15) s.WriteByte((byte)(type | count));
        else
        {
            s.WriteByte((byte)(type | 0x0F));
            WriteInt(s, count);
        }
    }

    private static void WriteSized(Stream s, ulong v, int size)
    {
        for (var i = size - 1; i >= 0; i--) s.WriteByte((byte)(v >> (8 * i)));
    }

    // ───────────────────────────── Lecture ─────────────────────────────

    public static object? Read(ReadOnlySpan<byte> data)
    {
        if (!IsBinaryPlist(data)) throw new FormatException("Pas un bplist00");
        var trailer = data[^32..];
        int offsetSize = trailer[6];
        int refSize = trailer[7];
        var numObjects = checked((int)BinaryPrimitives.ReadUInt64BigEndian(trailer[8..]));
        var topObject = checked((int)BinaryPrimitives.ReadUInt64BigEndian(trailer[16..]));
        var tableOffset = checked((int)BinaryPrimitives.ReadUInt64BigEndian(trailer[24..]));
        if (offsetSize is < 1 or > 8 || refSize is < 1 or > 8) throw new FormatException("Tailles invalides dans le trailer");
        if (tableOffset + (long)numObjects * offsetSize > data.Length - 32) throw new FormatException("Table des offsets hors limites");

        var offsets = new int[numObjects];
        for (var i = 0; i < numObjects; i++)
            offsets[i] = checked((int)ReadSized(data.Slice(tableOffset + i * offsetSize, offsetSize)));

        var reader = new Reader(data.ToArray(), offsets, refSize);
        return reader.ReadObject(topObject, 0);
    }

    private sealed class Reader(byte[] data, int[] offsets, int refSize)
    {
        public object? ReadObject(int index, int depth)
        {
            if (depth > 64) throw new FormatException("Plist trop profond (boucle ?)");
            if ((uint)index >= offsets.Length) throw new FormatException($"Référence d'objet invalide : {index}");
            var pos = offsets[index];
            var marker = data[pos];
            int type = marker >> 4, info = marker & 0x0F;
            pos++;
            switch (type)
            {
                case 0x0:
                    return info switch { 0x8 => false, 0x9 => true, _ => null };
                case 0x1:
                {
                    var len = 1 << info;
                    if (len == 16)
                    {
                        var hi = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(pos, 8));
                        var lo = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(pos + 8, 8));
                        if (hi != 0 && hi != ulong.MaxValue) throw new FormatException("Entier 128 bits non supporté");
                        return lo <= long.MaxValue ? (object)(long)lo : lo;
                    }
                    var raw = ReadSized(data.AsSpan(pos, len));
                    return len == 8 ? (long)raw : (object)(long)raw; // 1/2/4 octets : non signés
                }
                case 0x2:
                    return info switch
                    {
                        2 => (double)BinaryPrimitives.ReadSingleBigEndian(data.AsSpan(pos, 4)),
                        3 => BinaryPrimitives.ReadDoubleBigEndian(data.AsSpan(pos, 8)),
                        _ => throw new FormatException("Réel de taille inconnue"),
                    };
                case 0x3:
                    return AppleEpoch.AddSeconds(BinaryPrimitives.ReadDoubleBigEndian(data.AsSpan(pos, 8)));
                case 0x4:
                {
                    var n = ReadCount(info, ref pos);
                    return data.AsSpan(pos, n).ToArray();
                }
                case 0x5:
                {
                    var n = ReadCount(info, ref pos);
                    return Encoding.ASCII.GetString(data, pos, n);
                }
                case 0x6:
                {
                    var n = ReadCount(info, ref pos);
                    return Encoding.BigEndianUnicode.GetString(data, pos, n * 2);
                }
                case 0x7:
                {
                    var n = ReadCount(info, ref pos);
                    return Encoding.UTF8.GetString(data, pos, n);
                }
                case 0x8:
                    return new PlistUid(ReadSized(data.AsSpan(pos, info + 1)));
                case 0xA:
                case 0xC: // set : lu comme un tableau
                {
                    var n = ReadCount(info, ref pos);
                    var list = new List<object?>(n);
                    for (var i = 0; i < n; i++) list.Add(ReadObject(ReadRef(pos + i * refSize), depth + 1));
                    return list;
                }
                case 0xD:
                {
                    var n = ReadCount(info, ref pos);
                    var dict = new Dictionary<string, object?>(n);
                    for (var i = 0; i < n; i++)
                    {
                        var key = ReadObject(ReadRef(pos + i * refSize), depth + 1) as string
                                  ?? throw new FormatException("Clé de dictionnaire non textuelle");
                        dict[key] = ReadObject(ReadRef(pos + (n + i) * refSize), depth + 1);
                    }
                    return dict;
                }
                default:
                    throw new FormatException($"Marqueur plist inconnu 0x{marker:X2}");
            }
        }

        private int ReadRef(int pos) => checked((int)ReadSized(data.AsSpan(pos, refSize)));

        private int ReadCount(int info, ref int pos)
        {
            if (info != 0xF) return info;
            var marker = data[pos];
            if (marker >> 4 != 0x1) throw new FormatException("Longueur étendue invalide");
            var len = 1 << (marker & 0xF);
            var n = checked((int)ReadSized(data.AsSpan(pos + 1, len)));
            pos += 1 + len;
            return n;
        }
    }

    private static ulong ReadSized(ReadOnlySpan<byte> b)
    {
        ulong v = 0;
        foreach (var x in b) v = (v << 8) | x;
        return v;
    }

    // ───────────────────────────── Debug ─────────────────────────────

    /// <summary>Représentation texte compacte, pour les logs.</summary>
    public static string ToDebugString(object? o, int indent = 0)
    {
        var pad = new string(' ', indent * 2);
        return o switch
        {
            null => "null",
            string s => $"\"{s}\"",
            bool b => b ? "true" : "false",
            byte[] d => $"<data {Logging.Log.Hex(d, 32)}>",
            double d => d.ToString("R", CultureInfo.InvariantCulture),
            DateTime dt => dt.ToString("O"),
            IDictionary<string, object?> dict => dict.Count == 0 ? "{}" :
                "{\n" + string.Join(",\n", dict.Select(kv => $"{pad}  {kv.Key}: {ToDebugString(kv.Value, indent + 1)}")) + $"\n{pad}}}",
            IList<object?> list => list.Count == 0 ? "[]" :
                "[\n" + string.Join(",\n", list.Select(v => $"{pad}  {ToDebugString(v, indent + 1)}")) + $"\n{pad}]",
            _ => Convert.ToString(o, CultureInfo.InvariantCulture) ?? "?",
        };
    }
}
