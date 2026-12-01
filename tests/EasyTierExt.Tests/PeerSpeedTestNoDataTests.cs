using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PeerSpeedTest.Engine;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>下载方向一个字节都没收到时报失败（说明原因），不当作“0 Mbps”的测速结果。</summary>
public class PeerSpeedTestNoDataTests
{
    /// <summary>假的对端：同意会话；下载连接回复成功后 <paramref name="closeDownload"/> 为 true 时立即关闭，否则一直不发数据。</summary>
    private static async Task ServeAsync(TcpListener listener, bool closeDownload, CancellationToken ct)
    {
        var held = new List<TcpClient>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var tcp = await listener.AcceptTcpClientAsync(ct);
                held.Add(tcp);
                _ = Task.Run(async () =>
                {
                    var stream = tcp.GetStream();
                    var line = await new StreamReader(stream, Encoding.UTF8, leaveOpen: true).ReadLineAsync(ct);
                    using var req = JsonDocument.Parse(line!);
                    string op = req.RootElement.GetProperty("op").GetString()!;
                    string reply = op == "request" ? """{"ok":true,"v":2,"token":"t"}""" : """{"ok":true,"v":2}""";
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(reply + "\n"), ct);
                    if (op == "download" && closeDownload) tcp.Close();
                }, ct);
            }
        }
        catch
        {
        }
        finally
        {
            foreach (var t in held) t.Dispose();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Download_NoBytes_FailsWithReason(bool closeDownload)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var cts = new CancellationTokenSource();
        var serve = ServeAsync(listener, closeDownload, cts.Token);
        try
        {
            await using var client = new SpeedTestClient(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            await client.RequestSessionAsync("me", CancellationToken.None);
            var ex = await Assert.ThrowsAsync<SpeedTestException>(() => client.DownloadAsync(1, 1_500, null, CancellationToken.None));
            Assert.Equal(closeDownload ? SpeedTestClient.DownloadClosedMessage : SpeedTestClient.DownloadNoDataMessage, ex.Message);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            await serve;
        }
    }
}
