using Microsoft.Extensions.Logging;

namespace ExitLink.Application.Setup;

/// <summary>数据库初始化完成后才放行面板和后台服务。</summary>
public sealed class SetupState
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsInitialized => _ready.Task.IsCompletedSuccessfully;
    public Task WaitAsync(CancellationToken ct) => _ready.Task.WaitAsync(ct);

    public void Prepare(string dataDirectory, bool initialized, ILogger log)
    {
        if (initialized) Complete();

        // 仅清理旧版本遗留的凭据；文件是否存在不影响初始化状态。
        try { File.Delete(Path.Combine(dataDirectory, "setup.token")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "无法删除旧版初始化凭据文件，请手动清理。");
        }
    }

    internal void Complete() => _ready.TrySetResult();
}
