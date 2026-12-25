using System.Runtime.InteropServices;
using Microsoft.Extensions.Hosting;
using ExitLink.Application.Common;

namespace ExitLink.Infrastructure.Xray;

public static class XrayPathResolver
{
    public static string ResolveBinary(XrayOptions opts, IHostEnvironment env)
    {
        if (!string.IsNullOrWhiteSpace(opts.BinaryPath))
            return ResolveRelative(opts.BinaryPath, env);

        var fileName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "xray.exe" : "xray";
        return ResolveRelative(Path.Combine("tools", "xray", fileName), env);
    }

    public static string ResolveRelative(string path, IHostEnvironment env)
        => ExitLinkPathResolver.Resolve(path, env);
}
