namespace AirPlay2Win.Core.Config;

/// <summary>Réglages du récepteur (seront exposés dans l'interface au jalon 5).</summary>
public sealed class ReceiverSettings
{
    /// <summary>Nom affiché dans le menu AirPlay.</summary>
    public string Name { get; set; } = Environment.MachineName;

    /// <summary>Modèle annoncé (TXT model / am). Une chaîne non-Apple est acceptée par iOS.</summary>
    public string Model { get; set; } = "AirPlay2Win";

    /// <summary>Port RTSP/HTTP.</summary>
    public int RtspPort { get; set; } = 7000;

    /// <summary>Plage de ports pour eventPort/dataPort/controlPort (doit correspondre à scripts/firewall.ps1).</summary>
    public int DynamicPortFirst { get; set; } = 7001;
    public int DynamicPortLast { get; set; } = 7010;

    /// <summary>Version AirPlay annoncée (TXT srcvers / vs).</summary>
    public string SourceVersion { get; set; } = "366.0";

    /// <summary>Version du « firmware » (TXT fv).</summary>
    public string FirmwareVersion { get; set; } = "0.1.0";

    /// <summary>Forcer une interface réseau (nom ou index). Vide = choix automatique.</summary>
    public string? Interface { get; set; }

    /// <summary>Volume initial proposé à iOS, en dB AirPlay (-30..0, -144 = muet).</summary>
    public double InitialVolume { get; set; } = -15.0;
}
