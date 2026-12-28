using System.Net.Sockets;

namespace ExitLink.Web.Workers;

/// <summary>
/// 上游连通性探测：面板服务器直连客户落地的 SOCKS5 端口（现在链路是 客户端 → 面板入站 → 上游落地，不再经过 gp-forwarder）。
/// 先握手认证，能确认「端口通 + 账号密码对」，比单纯 ping 端口准。
/// </summary>
public static class UpstreamProbe
{
    public static async Task<(bool Ok, string? Error)> Socks5Async(string host, int port, string user, string pass, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await tcp.ConnectAsync(host, port, timeout.Token);
            var stream = tcp.GetStream();

            // 同时提出「无认证 / 用户名密码」两种方式，由上游挑。
            await stream.WriteAsync(new byte[] { 0x05, 0x02, 0x00, 0x02 }, timeout.Token);
            var greeting = new byte[2];
            await stream.ReadExactlyAsync(greeting, timeout.Token);
            if (greeting[0] != 0x05) return (false, $"上游不是 SOCKS5（返回 0x{greeting[0]:X2}）");
            if (greeting[1] == 0xFF) return (false, "上游拒绝了所有认证方式");
            if (greeting[1] != 0x02) return (true, null); // 不需要密码，端口和协议都正常

            var userBytes = System.Text.Encoding.UTF8.GetBytes(user);
            var passBytes = System.Text.Encoding.UTF8.GetBytes(pass);
            var auth = new byte[3 + userBytes.Length + passBytes.Length];
            auth[0] = 0x01;
            auth[1] = (byte)userBytes.Length;
            userBytes.CopyTo(auth, 2);
            auth[2 + userBytes.Length] = (byte)passBytes.Length;
            passBytes.CopyTo(auth, 3 + userBytes.Length);
            await stream.WriteAsync(auth, timeout.Token);
            var reply = new byte[2];
            await stream.ReadExactlyAsync(reply, timeout.Token);
            return reply[1] == 0x00 ? (true, null) : (false, "上游账号或密码不对（SOCKS5 认证失败）");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "连接上游超时（5 秒）");
        }
        catch (SocketException ex)
        {
            return (false, $"连不上上游（{ex.SocketErrorCode}）");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }
}
