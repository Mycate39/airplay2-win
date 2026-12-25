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

    /// <summary>Identifiant WASAPI du périphérique de sortie. Vide = périphérique par défaut.</summary>
    public string? OutputDeviceId { get; set; }

    /// <summary>
    /// Plage (dB) sur laquelle le curseur de volume iOS est réparti. 30 par défaut ;
    /// 20 = plus fort à mi-course ; 0 = ignorer le volume AirPlay (toujours plein volume).
    /// </summary>
    public double VolumeRangeDb { get; set; } = 30;

    /// <summary>
    /// Latence de sortie non mesurable par Windows (ms) : HDMI, écran, ampli, Bluetooth…
    /// À augmenter si le PC est EN RETARD sur le HomePod (il jouera plus tôt), à diminuer s'il est en avance.
    /// </summary>
    public double OutputLatencyMs { get; set; }

    /// <summary>
    /// Mesurer et compenser tout seul le retard des sorties virtuelles (cf. OutputDelayMonitor).
    /// <see cref="AutoLatencyTrimMs"/> remplace alors <see cref="OutputLatencyMs"/>, qui est conservé pour le mode manuel.
    /// </summary>
    public bool AutoLatency { get; set; } = true;

    /// <summary>Réglage fin (ms) ajouté au retard mesuré : traitement de l'écran ou de l'ampli, invisible pour Windows.</summary>
    public double AutoLatencyTrimMs { get; set; }

    /// <summary>Décalage manuel du mode en cours (ms).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public double ManualLatencyMs
    {
        get => AutoLatency ? AutoLatencyTrimMs : OutputLatencyMs;
        set { if (AutoLatency) AutoLatencyTrimMs = value; else OutputLatencyMs = value; }
    }

    /// <summary>Volume local en % (0..300, appliqué en plus du volume de l'iPhone ; au-delà de 100 = amplification avec limiteur).</summary>
    public double LocalGainPercent { get; set; } = 100;

    /// <summary>Volume proposé à iOS au tout premier lancement (ensuite : dernier volume reçu, cf. LastVolume), en dB AirPlay (-30..0, -144 = muet).</summary>
    public double InitialVolume { get; set; } = -15.0;
}
