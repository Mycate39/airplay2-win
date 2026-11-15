using System.Text;
using AirPlay2Win.Core.Plist;

namespace AirPlay2Win.Core.Rtsp;

/// <summary>Requête RTSP/1.0 ou HTTP/1.1 reçue de l'émetteur.</summary>
public sealed class RtspRequest
{
    public required string Method { get; init; }
    public required string Path { get; init; }
    public required string Protocol { get; init; }
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public byte[] Body { get; set; } = [];

    public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;

    public bool HasBinaryPlist => BinaryPlist.IsBinaryPlist(Body);

    public object? ReadPlist() => HasBinaryPlist ? BinaryPlist.Read(Body) : null;

    public override string ToString() => $"{Method} {Path} {Protocol}";

    public string Describe()
    {
        var sb = new StringBuilder().Append(this);
        foreach (var (k, v) in Headers) sb.Append($"\n    {k}: {v}");
        if (Body.Length > 0) sb.Append($"\n    [corps {Body.Length} octets]");
        return sb.ToString();
    }
}

/// <summary>Réponse à renvoyer, avec le même protocole que la requête.</summary>
public sealed class RtspResponse
{
    public int Status { get; set; } = 200;
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public byte[] Body { get; set; } = [];

    public static RtspResponse Ok() => new();
    public static RtspResponse WithStatus(int status) => new() { Status = status };

    public RtspResponse WithPlist(object root)
    {
        Body = BinaryPlist.Write(root);
        Headers["Content-Type"] = "application/x-apple-binary-plist";
        return this;
    }

    public RtspResponse WithBody(byte[] body, string contentType)
    {
        Body = body;
        Headers["Content-Type"] = contentType;
        return this;
    }

    public static string ReasonPhrase(int status) => status switch
    {
        200 => "OK",
        400 => "Bad Request",
        403 => "Forbidden",
        404 => "Not Found",
        453 => "Not Enough Bandwidth",
        455 => "Method Not Valid In This State",
        470 => "Connection Authorization Required",
        500 => "Internal Server Error",
        501 => "Not Implemented",
        _ => "Unknown",
    };

    public byte[] Serialize(string protocol)
    {
        var sb = new StringBuilder();
        sb.Append($"{protocol} {Status} {ReasonPhrase(Status)}\r\n");
        foreach (var (k, v) in Headers) sb.Append($"{k}: {v}\r\n");
        sb.Append($"Content-Length: {Body.Length}\r\n\r\n");
        var head = Encoding.ASCII.GetBytes(sb.ToString());
        var all = new byte[head.Length + Body.Length];
        head.CopyTo(all, 0);
        Body.CopyTo(all, head.Length);
        return all;
    }
}
