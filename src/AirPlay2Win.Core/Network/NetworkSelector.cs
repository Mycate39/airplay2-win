using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using AirPlay2Win.Core.Logging;

namespace AirPlay2Win.Core.Network;

public sealed record SelectedInterface(
    string Name,
    string Description,
    int Index,
    IPAddress IPv4,
    IReadOnlyList<IPAddress> IPv6,
    byte[] MacAddress);

/// <summary>
/// Choisit l'interface réseau à annoncer : active, avec une passerelle par défaut, et pas un
/// adaptateur virtuel (VirtualBox, Hyper-V, VMware, WSL…). Ces adaptateurs
/// (ex. 192.168.56.1) ne doivent jamais être annoncés à l'iPhone.
/// </summary>
public static class NetworkSelector
{
    private static readonly string[] VirtualMarkers =
        ["virtualbox", "hyper-v", "vmware", "vethernet", "wsl", "loopback", "tap-", "tunnel", "vpn", "wireguard", "tailscale", "zerotier"];

    public static SelectedInterface Select(string? forced = null)
    {
        var candidates = new List<(SelectedInterface Iface, int Score)>();

        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

            IPInterfaceProperties props;
            int index;
            try
            {
                props = ni.GetIPProperties();
                index = props.GetIPv4Properties().Index;
            }
            catch (NetworkInformationException) { continue; }

            var v4 = props.UnicastAddresses
                .Select(u => u.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && !IsLinkLocalV4(a));
            if (v4 is null) continue;

            var v6 = props.UnicastAddresses
                .Select(u => u.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetworkV6 && !IPAddress.IsLoopback(a))
                .ToList();

            var iface = new SelectedInterface(ni.Name, ni.Description, index, v4, v6, ni.GetPhysicalAddress().GetAddressBytes());

            var text = (ni.Name + " " + ni.Description).ToLowerInvariant();
            bool isVirtual = VirtualMarkers.Any(text.Contains);
            bool hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));

            if (forced is { Length: > 0 } &&
                (string.Equals(forced, ni.Name, StringComparison.OrdinalIgnoreCase) || forced == index.ToString() || forced == v4.ToString()))
            {
                Log.Info("reseau", $"Interface forcée : {Describe(iface)}");
                return iface;
            }

            int score = (hasGateway ? 100 : 0) + (isVirtual ? -1000 : 0)
                        + (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 10 : 0)
                        + (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 5 : 0);
            Log.Debug("reseau", $"Candidat {Describe(iface)} passerelle={hasGateway} virtuel={isVirtual} score={score}");
            candidates.Add((iface, score));
        }

        if (forced is { Length: > 0 })
            Log.Warn("reseau", $"Interface forcée « {forced} » introuvable, choix automatique.");

        var best = candidates.OrderByDescending(c => c.Score).FirstOrDefault();
        if (best.Iface is null)
            throw new InvalidOperationException("Aucune interface réseau IPv4 active trouvée.");
        if (best.Score < 0)
            Log.Warn("reseau", "Seules des interfaces virtuelles sont disponibles : l'iPhone ne verra probablement pas l'enceinte.");

        Log.Info("reseau", $"Interface retenue : {Describe(best.Iface)}");
        return best.Iface;
    }

    private static bool IsLinkLocalV4(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return b[0] == 169 && b[1] == 254;
    }

    private static string Describe(SelectedInterface i) =>
        $"« {i.Name} » ({i.Description}) index={i.Index} ipv4={i.IPv4} mac={Convert.ToHexString(i.MacAddress)}";
}
