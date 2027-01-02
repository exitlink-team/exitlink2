using ExitLink.Application.IpPool;
using ExitLink.Domain;
#if EXITLINK_COMMERCIAL_POLICY
using ExitLink.Commercial.Policy;
#endif

namespace ExitLink.Web.Services;

internal static class InventoryPolicyRegistration
{
    public static IServiceCollection AddInventoryPolicy(this IServiceCollection services)
    {
#if EXITLINK_COMMERCIAL_POLICY
        services.AddHttpClient(AccountVerifier.ClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(3);
            client.MaxResponseContentBufferSize = 64 * 1024;
        }).RemoveAllLoggers() // 查询串含用户名、token 头含核验凭据，禁止自动记录。
          .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        // 同一面板上的所有导入共用接口请求额度。
        services.AddSingleton<IAccountVerifier, AccountVerifier>();
        services.AddSingleton<IInventoryPolicy, CommercialInventoryPolicy>();
#else
        services.AddSingleton<IInventoryPolicy, DefaultInventoryPolicy>();
#endif
        return services.AddSingleton<InventoryPolicyAspect>();
    }
}
