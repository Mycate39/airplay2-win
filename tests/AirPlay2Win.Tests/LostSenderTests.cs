using System.Net;
using System.Net.Sockets;
using AirPlay2Win.Core.Rtsp;

namespace AirPlay2Win.Tests;

/// <summary>Un émetteur qui disparaît (Wi-Fi coupé) ne doit pas laisser de session morte.</summary>
public class LostSenderTests
{
    private sealed class Released(TaskCompletionSource<bool> done, RtspConnection conn) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { done.TrySetResult(conn.Lost); return ValueTask.CompletedTask; }
    }

    [Theory]
    [InlineData(true)]   // connexion coupée net : ce que voit l'app quand la sonde échoue
    [InlineData(false)]  // fermeture normale
    public async Task Emetteur_perdu_distingue_d_une_fermeture_normale(bool abort)
    {
        var port = abort ? 17040 : 17041; // 17000 à 17030 : PairingIntegrationTests, lancés en parallèle
        var released = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new RtspServer(port, (conn, _) =>
        {
            conn.Resources.Add(new Released(released, conn));
            return Task.FromResult(RtspResponse.Ok());
        }, "test");
        server.Start();

        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        await client.GetStream().WriteAsync("OPTIONS * RTSP/1.0\r\nCSeq: 1\r\n\r\n"u8.ToArray());
        Assert.True(await client.GetStream().ReadAsync(new byte[1024]) > 0);
        if (abort) client.Client.Close(0); // RST ; TcpClient.Close() enverrait d'abord un FIN
        else client.Close();

        Assert.Equal(abort, await released.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Connexion_morte_detectee_en_moins_de_20_secondes()
    {
        using var s = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
        RtspServer.EnableKeepAlive(s);
        int Tcp(SocketOptionName n) => (int)s.GetSocketOption(SocketOptionLevel.Tcp, n)!;
        Assert.NotEqual(0, (int)s.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!);
        Assert.InRange(Tcp(SocketOptionName.TcpKeepAliveTime) + Tcp(SocketOptionName.TcpKeepAliveInterval) * Tcp(SocketOptionName.TcpKeepAliveRetryCount), 10, 20);
    }
}
