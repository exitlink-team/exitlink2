using Certes;
using Certes.Acme;
using Certes.Acme.Resource;

namespace ExitLink.Web.Services;

internal static class IpCertificateIssuer
{
    public static async Task<string> IssueAsync(PanelTls tls, AcmeChallengeValidator validator,
        ILogger logger, CancellationToken cancellation)
    {
        var existing = File.Exists(tls.AccountFile);
        var key = existing ? KeyFactory.FromPem(File.ReadAllText(tls.AccountFile)) : KeyFactory.NewKey(KeyAlgorithm.ES256);
        if (!existing) PanelTls.WritePrivate(tls.AccountFile, key.ToPem());

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        using var registration = cancellation.Register(http.CancelPendingRequests);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ExitLink/1.0");
        var directory = WellKnownServers.LetsEncryptV2;
        var acme = new AcmeContext(directory, key, new AcmeHttpClient(directory, http));
        // ACME newAccount is idempotent with the same account key. No operator email required.
        await acme.NewAccount(Array.Empty<string>(), true);
        var order = await acme.NewOrderWithProfile(new[] { tls.Address.ToString() }, "shortlived");
        foreach (var auth in await order.Authorizations())
        {
            if ((await auth.Resource()).Status == AuthorizationStatus.Valid) continue;
            await validator.ValidateAsync(tls.Address, await auth.Challenges(), logger, cancellation);
        }

        var state = await order.Resource();
        while (state.Status == OrderStatus.Pending)
        {
            await Task.Delay(2000, cancellation);
            state = await order.Resource();
        }
        if (state.Status != OrderStatus.Ready) throw new AcmeException("Order not ready.");
        var certificateKey = KeyFactory.NewKey(KeyAlgorithm.ES256);
        state = await order.Finalize(new CsrInfo(), certificateKey);
        while (state.Status == OrderStatus.Processing)
        {
            await Task.Delay(2000, cancellation);
            state = await order.Resource();
        }
        if (state.Status != OrderStatus.Valid) throw new AcmeException("Order failed.");
        return (await order.Download()).ToPem(certificateKey);
    }
}
