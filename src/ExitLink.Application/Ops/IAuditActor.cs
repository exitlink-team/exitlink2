namespace ExitLink.Application.Ops;

/// <summary>当前操作人。页面里取登录账号，后台任务取 system。为 null 时按 admin 处理。</summary>
public interface IAuditActor
{
    string Name { get; }
}
