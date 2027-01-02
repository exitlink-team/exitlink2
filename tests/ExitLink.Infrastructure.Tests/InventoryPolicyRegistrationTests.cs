using System.Security.Cryptography;
using ExitLink.Application.IpPool;
using ExitLink.Domain;
using ExitLink.Domain.Enums;
using ExitLink.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class InventoryPolicyRegistrationTests
{
    private const string AssemblyName = "ExitLink.Commercial.Policy";

    [Fact]
    public void OnlyCommercialBuildRegistersThePinnedVerifierAndPolicy()
    {
        using var provider = new ServiceCollection().AddLogging().AddInventoryPolicy().BuildServiceProvider();
        var inner = provider.GetRequiredService<IInventoryPolicy>();
        var verifier = provider.GetService<IAccountVerifier>();
        var refs = typeof(InventoryPolicyRegistration).Assembly.GetReferencedAssemblies();
#if EXITLINK_COMMERCIAL_POLICY
        Assert.Contains(refs, a => a.Name == AssemblyName);
        Assert.NotNull(verifier);
        Assert.Same(verifier, provider.GetRequiredService<IAccountVerifier>());
        Assert.Null(verifier.Endpoint); // 无发布凭据的干净测试环境不发请求。
        Assert.Empty(verifier.GetType().Assembly.GetManifestResourceNames());
        var assembly = inner.GetType().Assembly;
        Assert.Equal(AssemblyName, assembly.GetName().Name);
        Assert.Same(assembly, verifier.GetType().Assembly);
        var path = Path.Combine(AppContext.BaseDirectory, AssemblyName + ".dll");
        Assert.Equal(path, assembly.Location);
        var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
        Assert.Equal($"{hash}  {AssemblyName}.dll", File.ReadAllText(path + ".sha256").TrimEnd());
#else
        Assert.IsType<DefaultInventoryPolicy>(inner);
        Assert.Null(verifier);
        Assert.DoesNotContain(refs, a => a.Name == AssemblyName);
        Assert.DoesNotContain(AppDomain.CurrentDomain.GetAssemblies(), a => a.GetName().Name == AssemblyName);
#endif
        var policy = provider.GetRequiredService<InventoryPolicyAspect>();
        Assert.Equal(AccountOwnership.Unknown, policy.Classify(null));
        Assert.Equal(AccountOwnership.Owned, policy.Classify(true));
        Assert.Equal(AccountOwnership.External, policy.Classify(false));
    }
}
