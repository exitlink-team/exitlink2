using System.Text.Json;
using System.Text.Json.Nodes;

namespace ExitLink.Application.Settings;

/// <summary>
/// HTTPS 入站的证书来源。留空表示由程序在数据目录的 proxy-tls 下自动生成自签证书；
/// 填写 certFile/keyFile 时使用指定的 PEM 文件（相对路径以数据目录为基准）。
/// 这两项存在协议行的 SettingsJson 里，不额外加数据库列，升级不需要迁移。
/// </summary>
public static class HttpsCertificateSettings
{
    public static (string CertFile, string KeyFile) Read(string? settingsJson)
    {
        if (string.IsNullOrWhiteSpace(settingsJson)) return ("", "");
        try
        {
            var root = JsonNode.Parse(settingsJson) as JsonObject;
            return (ReadString(root, "certFile"), ReadString(root, "keyFile"));
        }
        catch (JsonException)
        {
            return ("", "");
        }
    }

    public static string Write(string? settingsJson, string certFile, string keyFile)
    {
        JsonObject root;
        try
        {
            root = (JsonNode.Parse(string.IsNullOrWhiteSpace(settingsJson) ? "{}" : settingsJson) as JsonObject) ?? new JsonObject();
        }
        catch (JsonException)
        {
            root = new JsonObject();
        }

        root["certFile"] = certFile?.Trim() ?? "";
        root["keyFile"] = keyFile?.Trim() ?? "";
        root["allowTransparent"] ??= false;
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    private static string ReadString(JsonObject? obj, string key)
        => obj?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : "";
}
