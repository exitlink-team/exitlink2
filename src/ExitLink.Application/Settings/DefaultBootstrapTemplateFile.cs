using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace ExitLink.Application.Settings;

/// <summary>
/// 默认 Bootstrap 模板文件 xray-bootstrap-template.json：随程序发布在程序目录（和 appsettings.json 放在一起），不写在代码里。
/// 首次初始化（不含 REALITY 密钥）、「恢复内置默认模板」都从这里读；每次都重新读文件，改完下次读取就生效，不用重新编译。
/// 配置 Xray:BootstrapTemplatePath 可以换成别的文件，相对路径相对程序目录。
/// </summary>
public sealed class DefaultBootstrapTemplateFile
{
    public const string FileName = "xray-bootstrap-template.json";
    public const string PathSettingKey = "Xray:BootstrapTemplatePath";

    public DefaultBootstrapTemplateFile(string? path = null)
    {
        Path = string.IsNullOrWhiteSpace(path)
            ? System.IO.Path.Combine(AppContext.BaseDirectory, FileName)
            : System.IO.Path.GetFullPath(path.Trim(), AppContext.BaseDirectory);
    }

    public static DefaultBootstrapTemplateFile FromConfiguration(IConfiguration configuration)
        => new(configuration[PathSettingKey]);

    /// <summary>实际读取的文件（绝对路径）。</summary>
    public string Path { get; }

    /// <summary>读出模板原文。文件读不到、不是合法 JSON、没有带 REALITY 的 VLESS 入站时抛出 <see cref="InvalidOperationException"/>。</summary>
    public string Read()
    {
        string text;
        try
        {
            text = File.ReadAllText(Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"读不到默认模板文件 {Path}（{ex.Message}）。这个文件随程序发布；也可以用 {PathSettingKey} 指定别的文件。",
                ex);
        }

        _ = FindVlessReality(Parse(text));
        return text;
    }

    private JsonObject Parse(string text)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"默认模板文件 {Path} 不是合法 JSON：{ex.Message}", ex);
        }

        return root as JsonObject ?? throw new InvalidOperationException($"默认模板文件 {Path} 的内容要是一个 JSON 对象。");
    }

    /// <summary>主入口 inbound-vless 优先，没有就取第一个 VLESS 入站；生成启动配置要往它的 realitySettings 里写后台的 REALITY 设置。</summary>
    private JsonObject FindVlessReality(JsonObject root)
    {
        if (root["inbounds"] is not JsonArray inbounds)
            throw new InvalidOperationException($"默认模板文件 {Path} 里没有 inbounds 数组。");

        var vless = inbounds.OfType<JsonObject>()
            .Where(inbound => string.Equals(ReadScalar(inbound, "protocol"), "vless", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var main = vless.FirstOrDefault(inbound => ReadScalar(inbound, "tag") == "inbound-vless") ?? vless.FirstOrDefault();
        return main?["streamSettings"]?["realitySettings"] as JsonObject
            ?? throw new InvalidOperationException($"默认模板文件 {Path} 里没有带 streamSettings.realitySettings 的 VLESS 入站。");
    }

    private static string? ReadScalar(JsonNode? node, string key)
    {
        if (node?[key] is not JsonValue value)
            return null;
        if (value.TryGetValue<string>(out var text))
            return text;
        return value.TryGetValue<long>(out var number) ? number.ToString(CultureInfo.InvariantCulture) : null;
    }
}
