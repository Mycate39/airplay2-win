using System.Net;
using System.Runtime.InteropServices;
using AirPlay2Win.Core.Logging;

namespace AirPlay2Win.Core.Mdns;

/// <summary>
/// Un service DNS-SD enregistré via l'API Windows. Pour changer les TXT, l'API n'offre pas de mise
/// à jour : il faut désenregistrer puis réenregistrer (<see cref="UpdateAsync"/>).
/// </summary>
public sealed class MdnsService : IAsyncDisposable
{
    private readonly string _instanceName;
    private readonly string _serviceType;
    private readonly ushort _port;
    private readonly IPAddress _ipv4;
    private readonly uint _interfaceIndex;
    private readonly string _hostName;

    // Doit rester vivant tant que Windows peut appeler le callback.
    private readonly WindowsDnsSd.DnsServiceRegisterComplete _callback;
    private TaskCompletionSource<uint>? _pending;

    private IntPtr _request;
    private IntPtr _instance;
    private IntPtr _ip4;
    private bool _registered;

    /// <summary>Nom réellement obtenu (Windows peut le modifier en cas de conflit).</summary>
    public string? RegisteredName { get; private set; }

    public string FullName => $"{_instanceName}.{_serviceType}.local";

    public MdnsService(string instanceName, string serviceType, ushort port, IPAddress ipv4, int interfaceIndex)
    {
        _instanceName = instanceName;
        _serviceType = serviceType;
        _port = port;
        _ipv4 = ipv4;
        _interfaceIndex = (uint)interfaceIndex;
        _hostName = $"{Dns.GetHostName()}.local";
        _callback = OnComplete;
    }

    public async Task RegisterAsync(IReadOnlyList<KeyValuePair<string, string>> txt, CancellationToken ct = default)
    {
        if (_registered) throw new InvalidOperationException("Déjà enregistré");

        _ip4 = Marshal.AllocHGlobal(sizeof(uint));
        Marshal.WriteInt32(_ip4, BitConverter.ToInt32(_ipv4.GetAddressBytes()));

        var keys = txt.Select(kv => kv.Key).ToArray();
        var values = txt.Select(kv => kv.Value).ToArray();
        _instance = WindowsDnsSd.DnsServiceConstructInstance(
            FullName, _hostName, _ip4, IntPtr.Zero, _port, 0, 0, (uint)keys.Length, keys, values);
        if (_instance == IntPtr.Zero)
            throw new InvalidOperationException($"DnsServiceConstructInstance a échoué pour {FullName}");

        var req = new WindowsDnsSd.DNS_SERVICE_REGISTER_REQUEST
        {
            Version = WindowsDnsSd.DNS_QUERY_REQUEST_VERSION1,
            InterfaceIndex = _interfaceIndex,
            pServiceInstance = _instance,
            pRegisterCompletionCallback = Marshal.GetFunctionPointerForDelegate(_callback),
            pQueryContext = IntPtr.Zero,
            hCredentials = IntPtr.Zero,
            unicastEnabled = 0,
        };
        _request = Marshal.AllocHGlobal(Marshal.SizeOf<WindowsDnsSd.DNS_SERVICE_REGISTER_REQUEST>());
        Marshal.StructureToPtr(req, _request, false);

        _pending = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        Log.Debug("mdns", $"Enregistrement de {FullName} port {_port} ip {_ipv4} interface {_interfaceIndex} hôte {_hostName}");
        foreach (var (k, v) in txt) Log.Trace("mdns", $"  TXT {k}={v}");

        var rc = WindowsDnsSd.DnsServiceRegister(_request, IntPtr.Zero);
        if (rc != WindowsDnsSd.DNS_REQUEST_PENDING)
        {
            FreeNative();
            throw new InvalidOperationException($"DnsServiceRegister({FullName}) a renvoyé {rc}");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        uint status;
        try
        {
            status = await _pending.Task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // L'enregistrement reste peut-être actif côté Windows : on le considère comme tel pour pouvoir le retirer.
            _registered = true;
            Log.Warn("mdns", $"Pas de confirmation d'enregistrement pour {FullName} après 10 s.");
            return;
        }

        if (status != WindowsDnsSd.ERROR_SUCCESS)
        {
            FreeNative();
            throw new InvalidOperationException($"Enregistrement mDNS de {FullName} refusé (code {status})");
        }

        _registered = true;
        Log.Info("mdns", $"Service annoncé : {RegisteredName ?? FullName} (port {_port})");
    }

    public async Task UpdateAsync(IReadOnlyList<KeyValuePair<string, string>> txt, CancellationToken ct = default)
    {
        await UnregisterAsync();
        await RegisterAsync(txt, ct);
    }

    public async Task UnregisterAsync()
    {
        if (!_registered) return;
        _registered = false;
        _pending = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rc = WindowsDnsSd.DnsServiceDeRegister(_request, IntPtr.Zero);
        if (rc == WindowsDnsSd.DNS_REQUEST_PENDING)
        {
            try { await _pending.Task.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (TimeoutException) { Log.Warn("mdns", $"Pas de confirmation du retrait de {FullName}."); }
        }
        else
        {
            Log.Warn("mdns", $"DnsServiceDeRegister({FullName}) a renvoyé {rc}");
        }
        Log.Info("mdns", $"Service retiré : {FullName}");
        FreeNative();
    }

    private void OnComplete(uint status, IntPtr context, IntPtr instance)
    {
        try
        {
            if (instance != IntPtr.Zero)
            {
                var head = Marshal.PtrToStructure<WindowsDnsSd.DNS_SERVICE_INSTANCE_HEAD>(instance);
                RegisteredName = Marshal.PtrToStringUni(head.pszInstanceName);
            }
            Log.Debug("mdns", $"Callback DNS-SD pour {FullName} : statut {status}, nom « {RegisteredName} »");
        }
        catch (Exception ex)
        {
            Log.Error("mdns", "Erreur dans le callback DNS-SD", ex);
        }
        _pending?.TrySetResult(status);
    }

    private void FreeNative()
    {
        if (_instance != IntPtr.Zero) { WindowsDnsSd.DnsServiceFreeInstance(_instance); _instance = IntPtr.Zero; }
        if (_request != IntPtr.Zero) { Marshal.FreeHGlobal(_request); _request = IntPtr.Zero; }
        if (_ip4 != IntPtr.Zero) { Marshal.FreeHGlobal(_ip4); _ip4 = IntPtr.Zero; }
    }

    public async ValueTask DisposeAsync()
    {
        await UnregisterAsync();
        FreeNative();
    }
}
