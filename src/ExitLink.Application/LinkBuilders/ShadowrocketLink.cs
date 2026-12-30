using System.Text;
using ExitLink.Domain.Enums;

namespace ExitLink.Application.LinkBuilders;

/// <summary>
/// 小火煎（Shadowrocket）专用的 HTTP / HTTPS 导入链接。
/// 小火煎的代理导入只认 base64 凭据的写法，和浏览器 / curl / 系统代理要的明文写法不同，所以两种各生成一份：
/// HTTP：http://base64(用户名:密码)@主机:端口#备注
/// HTTPS：https://base64(用户名:密码@主机:端口)?method=auto&amp;tfo=1&amp;allowInsecure=1#备注
/// allowInsecure=1 用来忽略 HTTPS 入站的自签证书警告；换成正式证书后去掉即可。
/// </summary>
public static class ShadowrocketLink
{
    public static bool Supports(ProtocolCode code) => code is ProtocolCode.Http or ProtocolCode.Https;

    public static string Build(ProtocolCode code, string user, string pass, string host, int port, string remark)
    {
        var alias = Uri.EscapeDataString(remark);
        return code switch
        {
            ProtocolCode.Http => $"http://{Encode($"{user}:{pass}")}@{host}:{port}#{alias}",
            ProtocolCode.Https => $"https://{Encode($"{user}:{pass}@{host}:{port}")}?method=auto&tfo=1&allowInsecure=1#{alias}",
            _ => throw new InvalidOperationException("小火煎链接只适用于 HTTP / HTTPS 入站")
        };
    }

    private static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
}
