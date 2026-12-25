using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;
using ExitLink.Application.Common;

namespace ExitLink.Application.Data;

/// <summary>
/// 设计期工厂，让 dotnet ef 命令能脱离 Web 启动直接创建 DbContext。
/// 设计期从仓库根加载 Web appsettings，并按仓库根解析相对 SQLite 路径。
/// </summary>
public class AppDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var repoRoot = FindRepoRoot(Directory.GetCurrentDirectory());
        var webSettings = Path.Combine(repoRoot, "src", "ExitLink.Web", "appsettings.json");

        var cfg = new ConfigurationBuilder()
            .SetBasePath(repoRoot)
            .AddJsonFile(webSettings, optional: true)
            .AddEnvironmentVariables()
            .Build();

        var cs = cfg.GetConnectionString("Sqlite")
            ?? throw new InvalidOperationException("ConnectionStrings:Sqlite is required.");
        cs = ExitLinkSqliteConnectionString.Resolve(cs, repoRoot);

        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(cs)
            .Options;

        return new AppDbContext(opts);
    }

    private static string FindRepoRoot(string startPath)
    {
        var dir = new DirectoryInfo(startPath);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "ExitLink.Web", "appsettings.json")))
                return dir.FullName;
            dir = dir.Parent;
        }

        return Path.GetFullPath(Path.Combine(startPath, "..", ".."));
    }
}
