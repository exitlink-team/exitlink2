using ExitLink.Application.Data;

namespace ExitLink.Application.Abstractions;

/// <summary>验证、切换 Xray 启动配置，在新进程就绪后提交设置。</summary>
public interface IXrayConfigManager
{
    Task ApplyAsync(AppDbContext db, CancellationToken ct);
}
