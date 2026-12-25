using Microsoft.Extensions.Hosting;

namespace ExitLink.Application.Common;

public static class ExitLinkPathResolver
{
    public static string Resolve(string path, IHostEnvironment env)
    {
        if (Path.IsPathRooted(path)) return path;
        return Path.GetFullPath(Path.Combine(GetBasePath(env), path));
    }

    public static string GetBasePath(IHostEnvironment env)
    {
        if (!env.IsDevelopment()) return env.ContentRootPath;
        return IsSourceWebRoot(env.ContentRootPath)
            ? Path.GetFullPath(Path.Combine(env.ContentRootPath, "..", ".."))
            : env.ContentRootPath;
    }

    private static bool IsSourceWebRoot(string contentRootPath)
    {
        var dir = new DirectoryInfo(contentRootPath);
        return string.Equals(dir.Name, "ExitLink.Web", StringComparison.OrdinalIgnoreCase)
            && string.Equals(dir.Parent?.Name, "src", StringComparison.OrdinalIgnoreCase);
    }
}
