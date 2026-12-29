namespace ExitLink.Domain.Entities;

/// <summary>
/// 面板角色：一个角色就是一组「能进哪些板块」的权限。
/// admin 是内置超级角色（不看 Permissions，永远全开），其它角色按勾选的板块放行。
/// </summary>
public class PanelRole
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;

    /// <summary>内置角色不能删除、不能改名。</summary>
    public bool IsSystem { get; set; }

    /// <summary>备注：这个角色是给谁用的、能看到什么，写一句话免得以后忘了。</summary>
    public string Note { get; set; } = string.Empty;

    /// <summary>板块 key，逗号分隔：dashboard,nodes,online,traffic,customers,ops,tools,proxylogs,settings,update。</summary>
    public string Permissions { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
