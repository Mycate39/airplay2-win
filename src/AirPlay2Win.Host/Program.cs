using AirPlay2Win.Core.AirPlay;
using AirPlay2Win.Core.Config;
using AirPlay2Win.Core.Logging;
using AirPlay2Win.Core.Network;

// Hôte console utilisé pendant les jalons 1 à 4 (l'application de la zone de notification arrive au jalon 5).
// Usage : AirPlay2Win.Host [--name "Nom"] [--interface "Wi-Fi"] [--trace] [--volume-range 30] [--latency 0] [--latency 0]

var settings = new ReceiverSettings();
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--name" when i + 1 < args.Length: settings.Name = args[++i]; break;
        case "--interface" when i + 1 < args.Length: settings.Interface = args[++i]; break;
        case "--trace": Log.MinimumLevel = LogLevel.Trace; break;
        case "--latency" when i + 1 < args.Length:
            settings.AutoLatency = false;
            settings.OutputLatencyMs = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
        case "--volume-range" when i + 1 < args.Length:
            settings.VolumeRangeDb = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
        case "--help" or "-h":
            Console.WriteLine("AirPlay2Win.Host [--name \"Nom\"] [--interface \"Wi-Fi\"] [--trace] [--volume-range 30]");
            return 0;
    }
}

Console.OutputEncoding = System.Text.Encoding.UTF8;
Log.Info("hote", $"AirPlay2Win {typeof(AirPlayReceiver).Assembly.GetName().Version} — journaux dans {Log.Directory}");

try
{
    var iface = NetworkSelector.Select(settings.Interface);
    var identity = ReceiverIdentity.LoadOrCreate(preferredMac: iface.MacAddress);

    await using var receiver = new AirPlayReceiver(settings, identity, iface);
    await receiver.StartAsync();

    var stop = new TaskCompletionSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.TrySetResult(); };
    Log.Info("hote", "Ctrl+C pour arrêter.");
    await stop.Task;
    return 0;
}
catch (Exception ex)
{
    Log.Error("hote", "Échec du démarrage", ex);
    return 1;
}
finally
{
    Log.Flush();
}
