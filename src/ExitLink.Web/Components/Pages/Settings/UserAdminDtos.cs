namespace ExitLink.Web.Components.Pages.Settings;

/// <summary>新增账号弹窗的返回值。</summary>
public sealed record UserCreateResult(string Name, string Password, string Role);
