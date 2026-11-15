using AirPlay2Win.Core.AirPlay;
using AirPlay2Win.Core.Config;
using AirPlay2Win.Core.Logging;
using AirPlay2Win.Core.Network;

namespace AirPlay2Win.App;

/// <summary>Démarre, arrête et redémarre le récepteur (changement de nom, de sortie ou d'interface).</summary>
public sealed class ReceiverHost
{
    private readonly ReceiverSettings _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AirPlayReceiver? _receiver;

    public string? LastError { get; private set; }
    public bool IsRunning => _receiver is not null;

    /// <summary>Déclenché à chaque changement d'état (démarrage, arrêt, session).</summary>
    public event Action? Changed;

    public ReceiverHost(ReceiverSettings settings) => _settings = settings;

    public AirPlayReceiver.Snapshot? Snapshot() => _receiver?.GetSnapshot();

    public async Task StartAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_receiver is not null) return;
            var iface = NetworkSelector.Select(_settings.Interface);
            var identity = ReceiverIdentity.LoadOrCreate(preferredMac: iface.MacAddress);
            var receiver = new AirPlayReceiver(_settings, identity, iface);
            receiver.StatusChanged += () => Changed?.Invoke();
            try
            {
                await receiver.StartAsync();
            }
            catch
            {
                await receiver.DisposeAsync();
                throw;
            }
            _receiver = receiver;
            LastError = null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Log.Error("app", "Le récepteur n'a pas pu démarrer", ex);
        }
        finally
        {
            _gate.Release();
            Changed?.Invoke();
        }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_receiver is null) return;
            await _receiver.DisposeAsync();
            _receiver = null;
        }
        finally
        {
            _gate.Release();
            Changed?.Invoke();
        }
    }

    public async Task RestartAsync()
    {
        Log.Info("app", "Redémarrage du récepteur avec les nouveaux réglages");
        await StopAsync();
        await StartAsync();
    }

    /// <summary>Réglages applicables sans couper la lecture (volume local, latence).</summary>
    public void ApplyLive() => _receiver?.ApplyLiveSettings();
}
