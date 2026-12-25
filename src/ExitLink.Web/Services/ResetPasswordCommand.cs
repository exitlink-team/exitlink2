using Microsoft.EntityFrameworkCore;
using ExitLink.Application.Abstractions;
using ExitLink.Application.Data;
using ExitLink.Application.Users;

namespace ExitLink.Web.Services;

internal static class ResetPasswordCommand
{
    public static async Task<int> RunAsync(string databasePath, IServiceProvider services)
    {
        if (!File.Exists(databasePath)) return Fail("数据库不存在，请先运行首次初始化向导。");
        var db = services.GetRequiredService<AppDbContext>();
        await db.Database.OpenConnectionAsync();
        await db.EnsureCompatibleDatabaseAsync();
        if ((await db.Database.GetPendingMigrationsAsync()).Any()) return Fail("请先启动面板完成数据库迁移。");
        var user = await db.Users.SingleOrDefaultAsync();
        if (user is null) return Fail("请先运行首次初始化向导。");
        var policy = services.GetRequiredService<AdminPasswordPolicy>();
        Console.WriteLine($"重置管理员 {user.Username} 的密码（至少 {policy.MinimumLength} 个字符）。");
        var password = ReadPassword("新密码：");
        var confirmation = ReadPassword("确认密码：");
        if (policy.Validate(password, confirmation) is { } error) return Fail(error);
        user.PasswordHash = services.GetRequiredService<IPasswordHasherService>().Hash(user, password!);
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        Console.WriteLine("密码已重置。旧的登录全部失效，已打开的页面会在 1 分钟内退出，请用新密码登录。");
        return 0;
    }

    private static string? ReadPassword(string prompt)
    {
        Console.Write(prompt);
        if (Console.IsInputRedirected) return Console.ReadLine();
        var text = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return text.ToString(); }
            if (key.Key == ConsoleKey.Backspace && text.Length > 0) text.Length--;
            else if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
        }
    }

    private static int Fail(string error)
    {
        Console.Error.WriteLine(error);
        return 1;
    }
}
