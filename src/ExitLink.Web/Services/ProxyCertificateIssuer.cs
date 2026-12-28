using Certes;
using Certes.Acme;

namespace ExitLink.Web.Services;

/// <summary>
/// 给 HTTPS 入站签正式证书（DNS-01）：域名 A 记录指向本机，TXT 记录交给 Cloudflare API 写，
/// 因此本机不用开放 80 端口。签下来的证书落在 &lt;数据目录&gt;/proxy-tls/le.crt + le.key，
/// BootstrapConfigWriter 在生成快照时会优先用它（见 ProxyTlsCertificate.Resolve）。
/// </summary>
internal static class ProxyCertificateIssuer
{
    public static string CertPath(string dataDirectory) => Path.Combine(dataDirectory, "proxy-tls", "le.crt");
    public static string KeyPath(string dataDirectory) => Path.Combine(dataDirectory, "proxy-tls", "le.key");
    private static string AccountPath(string dataDirectory) => Path.Combine(dataDirectory, "proxy-tls", "acme-account.pem");

    public static async Task<string> IssueAsync(string dataDirectory, string domain, CloudflareDns dns, ILogger logger,
        CancellationToken cancellation)
    {
        System.IO.Directory.CreateDirectory(Path.Combine(dataDirectory, "proxy-tls"));
        var accountFile = AccountPath(dataDirectory);
        var hasAccount = File.Exists(accountFile);
        var key = hasAccount ? KeyFactory.FromPem(File.ReadAllText(accountFile)) : KeyFactory.NewKey(KeyAlgorithm.ES256);
        if (!hasAccount) WritePrivate(accountFile, key.ToPem());

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        using var registration = cancellation.Register(http.CancelPendingRequests);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ExitLink/1.0");
        var directory = WellKnownServers.LetsEncryptV2;
        var acme = new AcmeContext(directory, key, new AcmeHttpClient(directory, http));
        await acme.NewAccount(Array.Empty<string>(), true);

        var order = await acme.NewOrder(new[] { domain });
        var cleanup = new List<(string Zone, string RecordId)>();
        try
        {
            foreach (var auth in await order.Authorizations())
            {
                if ((await auth.Resource()).Status == Certes.Acme.Resource.AuthorizationStatus.Valid) continue;
                var challenge = await auth.Dns();
                var keyAuthz = challenge.KeyAuthz;
                var txtValue = acme.AccountKey.DnsTxt(keyAuthz);
                var (recordId, fqdn) = await dns.UpsertTxtAsync(domain, txtValue, cancellation);
                cleanup.Add((domain, recordId));
                logger.LogInformation("DNS-01：等待 TXT {Fqdn} 生效", fqdn);
                await Task.Delay(TimeSpan.FromSeconds(20), cancellation);

                var attempts = 0;
                while (true)
                {
                    await challenge.Validate();
                    var authzState = (await auth.Resource()).Status;
                    if (authzState == Certes.Acme.Resource.AuthorizationStatus.Valid) break;
                    if (authzState == Certes.Acme.Resource.AuthorizationStatus.Invalid && ++attempts >= 3)
                        throw new AcmeException(await DescribeAsync(auth, cancellation));
                    if (++attempts >= 6)
                        throw new AcmeException("DNS 记录传播太慢，DNS-01 校验一直没通过（TXT 已写入，稍后重试即可）");
                    await Task.Delay(TimeSpan.FromSeconds(15), cancellation);
                }
            }

            var state = await order.Resource();
            if (state.Status == Certes.Acme.Resource.OrderStatus.Pending)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellation);
                state = await order.Resource();
            }
            if (state.Status != Certes.Acme.Resource.OrderStatus.Ready) throw new AcmeException($"订单状态异常：{state.Status}");

            var certificateKey = KeyFactory.NewKey(KeyAlgorithm.ES256);
            state = await order.Finalize(new CsrInfo { CommonName = domain }, certificateKey);
            while (state.Status == Certes.Acme.Resource.OrderStatus.Processing)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellation);
                state = await order.Resource();
            }
            if (state.Status != Certes.Acme.Resource.OrderStatus.Valid) throw new AcmeException($"签发失败：{state.Status}");

            var pem = (await order.Download()).ToPem(certificateKey);
            Write(CertPath(dataDirectory), pem);
            Write(KeyPath(dataDirectory), certificateKey.ToPem());
            logger.LogInformation("DNS-01：{Domain} 正式证书已写入 {Path}", domain, CertPath(dataDirectory));
            return pem;
        }
        finally
        {
            foreach (var (zone, recordId) in cleanup)
            {
                try { await dns.DeleteRecordAsync(zone, recordId, CancellationToken.None); }
                catch (Exception ex) { logger.LogWarning(ex, "DNS-01：清理 TXT 记录失败，可手动去 Cloudflare 删"); }
            }
        }
    }

    private static async Task<string> DescribeAsync(IAuthorizationContext auth, CancellationToken ct)
    {
        var resource = await auth.Resource();
        var errors = resource.Challenges?
            .SelectMany(c => c.Error is null ? [] : new[] { $"{c.Type}: {c.Error.Type} {c.Error.Detail}" })
            .ToList() ?? [];
        return errors.Count == 0
            ? "DNS-01 校验失败：域名 A 记录是否指向本机？Cloudflare 是否开了「代理（橙云）」？开了会让 ACME 校验走到 Cloudflare 而不通，请改成「仅 DNS」。"
            : "DNS-01 校验失败：" + string.Join("；", errors);
    }

    private static void Write(string path, string pem)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(path, options);
        using var writer = new StreamWriter(stream);
        writer.Write(pem);
    }

    private static void WritePrivate(string path, string pem) => Write(path, pem);
}
