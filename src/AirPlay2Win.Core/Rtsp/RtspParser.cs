using System.Text;

namespace AirPlay2Win.Core.Rtsp;

/// <summary>
/// Découpe un flux d'octets en requêtes RTSP/HTTP (en-têtes texte + corps de Content-Length octets).
/// Indépendant du transport : au jalon 2, on lui donnera les octets déchiffrés.
/// </summary>
public sealed class RtspParser
{
    public const int MaxHeaderBytes = 64 * 1024;
    public const int MaxBodyBytes = 16 * 1024 * 1024;

    private readonly List<byte> _buffer = new();

    public void Feed(ReadOnlySpan<byte> data)
    {
        foreach (var b in data) _buffer.Add(b);
    }

    public int Buffered => _buffer.Count;

    /// <summary>Renvoie la prochaine requête complète, ou null s'il manque des octets.</summary>
    public RtspRequest? TryParse()
    {
        var headerEnd = FindHeaderEnd();
        if (headerEnd < 0)
        {
            if (_buffer.Count > MaxHeaderBytes) throw new FormatException("En-têtes trop longs");
            return null;
        }

        var headerText = Encoding.UTF8.GetString(_buffer.GetRange(0, headerEnd).ToArray());
        var lines = headerText.Split("\r\n");
        var requestLine = lines[0].Split(' ');
        if (requestLine.Length < 3) throw new FormatException($"Ligne de requête invalide : « {lines[0]} »");

        var req = new RtspRequest
        {
            Method = requestLine[0],
            Path = requestLine[1],
            Protocol = requestLine[^1],
        };
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            req.Headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        var length = 0;
        if (req.Header("Content-Length") is { } cl && (!int.TryParse(cl, out length) || length < 0 || length > MaxBodyBytes))
            throw new FormatException($"Content-Length invalide : {cl}");

        var total = headerEnd + 4 + length;
        if (_buffer.Count < total) return null;

        req.Body = _buffer.GetRange(headerEnd + 4, length).ToArray();
        _buffer.RemoveRange(0, total);
        return req;
    }

    private int FindHeaderEnd()
    {
        for (var i = 0; i + 3 < _buffer.Count; i++)
            if (_buffer[i] == '\r' && _buffer[i + 1] == '\n' && _buffer[i + 2] == '\r' && _buffer[i + 3] == '\n')
                return i;
        return -1;
    }
}
