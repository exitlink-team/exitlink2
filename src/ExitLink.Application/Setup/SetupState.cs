using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace ExitLink.Application.Setup;

/// <summary>持久化的完成标志是完整的管理员、网关和协议记录；专属链接凭据只供安装者读取。</summary>
public sealed class SetupState
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private byte[]? _tokenHash;
    private string? _tokenPath;

    public bool IsInitialized => _ready.Task.IsCompletedSuccessfully;
    public Task WaitAsync(CancellationToken ct) => _ready.Task.WaitAsync(ct);

    public string? Prepare(string dataDirectory, bool initialized, ILogger log)
    {
        _tokenPath = Path.Combine(dataDirectory, "setup.token");
        if (initialized)
        {
            Complete(log);
            return null;
        }

        // 未完成时每次启动轮换链接凭据，绝不信任磁盘上的旧值。
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(24));
        File.Delete(_tokenPath);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(_tokenPath, options))
            stream.Write(Encoding.UTF8.GetBytes(token));
        _tokenHash = Digest(token);
        return token;
    }

    // 直连权限由 Web 层逐次判断，仍须在本次启动的初始化窗口内。
    public bool CanInitialize(string? token, bool trustedAccess) =>
        trustedAccess ? !IsInitialized && _tokenHash is not null : Verify(token);

    public bool Verify(string? token) => !IsInitialized && _tokenHash is { } expected &&
        token is { Length: <= 128 } && CryptographicOperations.FixedTimeEquals(expected, Digest(token.Trim()));

    private static byte[] Digest(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    internal void Complete(ILogger log)
    {
        _tokenHash = null;
        _ready.TrySetResult();
        try
        {
            if (_tokenPath is not null) File.Delete(_tokenPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "专属链接已失效，无法删除文件 {Path}，请手动删除。", _tokenPath);
        }
    }
}
