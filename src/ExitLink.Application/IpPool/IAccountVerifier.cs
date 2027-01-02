namespace ExitLink.Application.IpPool;

/// <summary>按上游用户名核验账号归属。仅返回有明确结论的账号，缺失不等于不匹配。</summary>
public interface IAccountVerifier
{
    /// <summary>实际接收方；未配置时为 null，不得发送请求。</summary>
    Uri? Endpoint { get; }
    Task<IReadOnlyDictionary<string, bool>> VerifyAsync(IEnumerable<string> usernames, CancellationToken ct);
}
