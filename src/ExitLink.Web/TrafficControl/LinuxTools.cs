using System.Diagnostics;
using System.Text.Json;

namespace ExitLink.Web.TrafficControl;

/// <summary>Fixed tools, separate arguments, bounded execution. Do not log addresses or rule text.</summary>
internal sealed class LinuxTools
{
    private static readonly string[] Directories = ["/usr/sbin", "/sbin", "/usr/bin", "/bin"];
    private static string Locate(string name) => Directories.Select(d => Path.Combine(d, name))
        .FirstOrDefault(File.Exists) ?? throw new FileNotFoundException($"Missing {name}");

    private readonly string _tc = Locate("tc"), _ip = Locate("ip"), _nft = Locate("nft");
    public string Tc(params string[] args) => Exec(_tc, args);
    public void Ip(params string[] args) => Exec(_ip, args);
    public void Nft(string script) => Exec(_nft, ["-f", "-"], script);
    public JsonElement Routes(string address) => Json(Exec(_ip, ["-j", "route", "get", address, "mark", "0x01000000"]));
    public JsonElement Queues() => Json(Tc("-j", "qdisc", "show"));
    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);

    private static string Exec(string tool, string[] args, string? input = null)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(tool)
            {
                UseShellExecute = false, RedirectStandardOutput = true,
                RedirectStandardError = true, RedirectStandardInput = input != null
            }
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.StartInfo.Environment["LC_ALL"] = "C";
        process.Start();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            if (input != null)
            {
                process.StandardInput.Write(input);
                process.StandardInput.Close();
            }
            if (!process.WaitForExit(5000)) throw new TimeoutException(Path.GetFileName(tool));
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"{Path.GetFileName(tool)} failed ({process.ExitCode})");
            return output.GetAwaiter().GetResult();
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            _ = error.GetAwaiter().GetResult();
        }
    }
}
