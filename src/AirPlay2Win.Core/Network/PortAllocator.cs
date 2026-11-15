using System.Net;
using System.Net.Sockets;
using AirPlay2Win.Core.Logging;

namespace AirPlay2Win.Core.Network;

/// <summary>
/// Attribue les ports « dynamiques » (eventPort, dataPort, controlPort) dans une plage fixe,
/// pour que le pare-feu n'ait à ouvrir que cette plage (cf. scripts/firewall.ps1).
/// </summary>
public sealed class PortAllocator(int first, int last)
{
    public TcpListener ListenTcp(string purpose)
    {
        for (var port = first; port <= last; port++)
        {
            var listener = new TcpListener(IPAddress.IPv6Any, port);
            listener.Server.DualMode = true;
            try
            {
                listener.Start();
                Log.Debug("ports", $"TCP {port} attribué ({purpose})");
                return listener;
            }
            catch (SocketException)
            {
                listener.Stop();
            }
        }
        throw new InvalidOperationException($"Aucun port TCP libre entre {first} et {last} pour {purpose}.");
    }

    public UdpClient BindUdp(string purpose)
    {
        for (var port = first; port <= last; port++)
        {
            try
            {
                var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = true };
                socket.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
                Log.Debug("ports", $"UDP {port} attribué ({purpose})");
                return new UdpClient { Client = socket };
            }
            catch (SocketException) { /* port pris, suivant */ }
        }
        throw new InvalidOperationException($"Aucun port UDP libre entre {first} et {last} pour {purpose}.");
    }
}
