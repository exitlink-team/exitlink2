using System.Net;
using System.Net.Mail;
using ExitLink.Application.Data;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Services;

/// <summary>
/// 邮件通道（SMTP）：告警另外发一份到邮箱，设置页可一键发测试信。
/// 只在国内常见邮箱（QQ/163/阿里企业邮）上验证过 SSL 465 与 STARTTLS 587 两种。
/// </summary>
public sealed class MailNotifier(IDbContextFactory<AppDbContext> dbf, ILogger<MailNotifier> log)
{
    public async Task<(bool Ok, string Message)> SendAsync(string subject, string body, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var cfg = await db.GatewayConfigs.AsNoTracking().FirstOrDefaultAsync(ct);
        if (cfg is null || string.IsNullOrWhiteSpace(cfg.SmtpHost))
            return (false, "还没配 SMTP 主机");
        if (string.IsNullOrWhiteSpace(cfg.SmtpTo))
            return (false, "还没填收件人");

        try
        {
            using var client = new SmtpClient(cfg.SmtpHost.Trim(), cfg.SmtpPort <= 0 ? 465 : cfg.SmtpPort)
            {
                EnableSsl = cfg.SmtpSsl,
                DeliveryMethod = SmtpDeliveryMethod.Network
            };
            if (!string.IsNullOrWhiteSpace(cfg.SmtpUser))
                client.Credentials = new NetworkCredential(cfg.SmtpUser.Trim(), cfg.SmtpPassword ?? string.Empty);

            var from = string.IsNullOrWhiteSpace(cfg.SmtpFrom) ? cfg.SmtpUser : cfg.SmtpFrom;
            using var mail = new MailMessage
            {
                From = new MailAddress(from!.Trim(), "ExitLink"),
                Subject = subject,
                Body = body,
                IsBodyHtml = false,
                BodyEncoding = System.Text.Encoding.UTF8,
                SubjectEncoding = System.Text.Encoding.UTF8
            };
            foreach (var to in cfg.SmtpTo.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                mail.To.Add(to);

            await client.SendMailAsync(mail, ct);
            return (true, "邮件已发出");
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "邮件发送失败");
            return (false, $"发送失败：{ex.Message}");
        }
    }
}
