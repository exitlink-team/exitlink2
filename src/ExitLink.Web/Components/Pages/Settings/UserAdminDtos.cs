namespace ExitLink.Web.Components.Pages.Settings;

/// <summary>新增账号弹窗的返回值。</summary>
public sealed record UserCreateResult(string Name, string Password, string Role);

/// <summary>角色编辑弹窗的返回值。</summary>
public sealed record RoleEditResult(long? Id, string Name, string Note, List<string> Perms);
