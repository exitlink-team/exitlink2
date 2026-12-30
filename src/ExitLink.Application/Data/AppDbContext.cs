using Microsoft.EntityFrameworkCore;
using ExitLink.Domain.Entities;

namespace ExitLink.Application.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<SystemUser> Users => Set<SystemUser>();
    public DbSet<IpEntry> IpEntries => Set<IpEntry>();
    public DbSet<Protocol> Protocols => Set<Protocol>();
    public DbSet<IpEntryProtocol> IpEntryProtocols => Set<IpEntryProtocol>();
    public DbSet<GatewayConfig> GatewayConfigs => Set<GatewayConfig>();
    public DbSet<SubscriptionToken> Subscriptions => Set<SubscriptionToken>();
    public DbSet<EntryTrafficDaily> EntryTrafficDailies => Set<EntryTrafficDaily>();
    public DbSet<MetricsHour> MetricsHours => Set<MetricsHour>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<ProxyLogEvent> ProxyLogEvents => Set<ProxyLogEvent>();
    public DbSet<PanelNotification> PanelNotifications => Set<PanelNotification>();
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<ApiToken> ApiTokens => Set<ApiToken>();
    public DbSet<NodeSpeedSample> NodeSpeedSamples => Set<NodeSpeedSample>();
    public DbSet<PanelRole> Roles => Set<PanelRole>();
    public DbSet<RenewalRequest> RenewalRequests => Set<RenewalRequest>();
    public DbSet<CustomerTicket> CustomerTickets => Set<CustomerTicket>();
    public DbSet<PlanTemplate> PlanTemplates => Set<PlanTemplate>();
    public DbSet<GroupSla> GroupSlas => Set<GroupSla>();

    // === 售卖门户 / IP 库存 ===
    public DbSet<IpSegment> IpSegments => Set<IpSegment>();
    public DbSet<IpStockIp> IpStockIps => Set<IpStockIp>();
    public DbSet<IpProduct> IpProducts => Set<IpProduct>();
    public DbSet<IpOrder> IpOrders => Set<IpOrder>();
    public DbSet<IpOrderItem> IpOrderItems => Set<IpOrderItem>();
    public DbSet<PortalAccount> PortalAccounts => Set<PortalAccount>();

    /// <summary>禁止使用旧版或其他应用的数据库。连接打开后、启用 WAL 和迁移前检查。</summary>
    public async Task EnsureCompatibleDatabaseAsync(CancellationToken ct = default)
    {
        var applied = (await Database.GetAppliedMigrationsAsync(ct)).ToArray();
        if (applied.Length == 0)
        {
            // 只有真正空的库才能执行新的 InitialCreate，避免覆盖没有迁移记录的旧库。
            await using var command = Database.GetDbConnection().CreateCommand();
            command.CommandText = """
                SELECT 1 FROM sqlite_master WHERE type = 'table'
                  AND name NOT GLOB 'sqlite_*' AND name NOT IN ('__EFMigrationsHistory', '__EFMigrationsLock') LIMIT 1
                """;
            if (await command.ExecuteScalarAsync(ct) is null) return;
        }
        else if (!applied.Except(Database.GetMigrations()).Any())
        {
            return;
        }
        throw new InvalidOperationException("数据库与 ExitLink 不兼容。请为开源版指定独立的数据目录，不要复用旧版数据库。");
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<SystemUser>(e =>
        {
            e.ToTable("SystemUser");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Username).IsUnique();
            e.Property(x => x.Username).IsRequired().HasMaxLength(64);
            e.Property(x => x.DisplayName).IsRequired().HasMaxLength(32).HasDefaultValue("");
            e.Property(x => x.PasswordHash).IsRequired();
            e.Property(x => x.Role).IsRequired().HasMaxLength(32).HasDefaultValue("admin");
            e.Property(x => x.Enabled).HasDefaultValue(true);
            e.Property(x => x.ScopeCustomers).HasMaxLength(1000);
        });

        b.Entity<IpSegment>(e =>
        {
            e.ToTable("IpSegment");
            e.HasIndex(x => x.Cidr).IsUnique();
            e.Property(x => x.Cidr).HasMaxLength(32).IsRequired();
            e.Property(x => x.IpType).HasMaxLength(16).IsRequired();
            e.Property(x => x.Region).HasMaxLength(64).IsRequired();
            e.Property(x => x.Operator).HasMaxLength(64).IsRequired();
            e.Property(x => x.Asn).HasMaxLength(32);
            e.Property(x => x.Note).HasMaxLength(256);
        });

        b.Entity<IpStockIp>(e =>
        {
            e.ToTable("IpStockIp");
            e.HasIndex(x => x.Address).IsUnique();
            e.HasIndex(x => new { x.SegmentId, x.Status });
            e.HasIndex(x => x.CustomerId);
            e.Property(x => x.Address).HasMaxLength(45).IsRequired();
            e.Property(x => x.Username).HasMaxLength(64);
            e.Property(x => x.Password).HasMaxLength(64);
            e.Property(x => x.Note).HasMaxLength(256);
        });

        b.Entity<IpProduct>(e =>
        {
            e.ToTable("IpProduct");
            e.HasIndex(x => x.Code).IsUnique();
            e.Property(x => x.Code).HasMaxLength(32).IsRequired();
            e.Property(x => x.Name).HasMaxLength(64).IsRequired();
            e.Property(x => x.IpType).HasMaxLength(16).IsRequired();
            e.Property(x => x.Region).HasMaxLength(64);
            e.Property(x => x.Billing).HasMaxLength(24).IsRequired();
            e.Property(x => x.Description).HasMaxLength(512);
        });

        b.Entity<IpOrder>(e =>
        {
            e.ToTable("IpOrder");
            e.HasIndex(x => x.OrderNo).IsUnique();
            e.HasIndex(x => new { x.CustomerId, x.CreatedAt });
            e.Property(x => x.OrderNo).HasMaxLength(32).IsRequired();
            e.Property(x => x.IpType).HasMaxLength(16).IsRequired();
            e.Property(x => x.Region).HasMaxLength(64);
            e.Property(x => x.Mode).HasMaxLength(8).IsRequired();
            e.Property(x => x.RequestedCidr).HasMaxLength(32);
            e.Property(x => x.Status).HasMaxLength(16).IsRequired();
            e.Property(x => x.Remark).HasMaxLength(32);
            e.Property(x => x.FailReason).HasMaxLength(256);
        });

        b.Entity<IpOrderItem>(e =>
        {
            e.ToTable("IpOrderItem");
            e.HasIndex(x => x.OrderId);
            e.Property(x => x.Address).HasMaxLength(45).IsRequired();
        });

        b.Entity<PortalAccount>(e =>
        {
            e.ToTable("PortalAccount");
            e.HasIndex(x => x.Email).IsUnique();
            e.HasIndex(x => x.CustomerId).IsUnique();
            e.Property(x => x.Email).HasMaxLength(128).IsRequired();
            e.Property(x => x.Phone).HasMaxLength(32);
            e.Property(x => x.PasswordHash).HasMaxLength(256).IsRequired();
            e.Property(x => x.DisplayName).HasMaxLength(64);
        });

        b.Entity<PlanTemplate>(e =>
        {
            e.ToTable("PlanTemplate");
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Name).HasMaxLength(64).IsRequired();
            e.Property(x => x.Note).HasMaxLength(256);
        });

        b.Entity<GroupSla>(e =>
        {
            e.ToTable("GroupSla");
            e.HasIndex(x => x.GroupName).IsUnique();
            e.Property(x => x.GroupName).HasMaxLength(64).IsRequired();
            e.Property(x => x.Note).HasMaxLength(256);
        });

        b.Entity<RenewalRequest>(e =>
        {
            e.ToTable("RenewalRequest");
            e.HasIndex(x => new { x.Status, x.CreatedAt });
            e.Property(x => x.CustomerName).HasMaxLength(64);
            e.Property(x => x.Note).HasMaxLength(500);
            e.Property(x => x.Source).HasMaxLength(16);
            e.Property(x => x.HandledBy).HasMaxLength(64);
            e.Property(x => x.HandledNote).HasMaxLength(500);
        });

        b.Entity<CustomerTicket>(e =>
        {
            e.ToTable("CustomerTicket");
            e.HasIndex(x => new { x.Status, x.CreatedAt });
            e.HasIndex(x => x.CustomerId);
            e.Property(x => x.CustomerName).HasMaxLength(64);
            e.Property(x => x.Subject).HasMaxLength(120);
            e.Property(x => x.Body).HasMaxLength(2000);
            e.Property(x => x.Reply).HasMaxLength(2000);
            e.Property(x => x.RepliedBy).HasMaxLength(64);
        });

        b.Entity<PanelRole>(e =>
        {
            e.ToTable("PanelRole");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Name).IsRequired().HasMaxLength(32);
            e.Property(x => x.Permissions).IsRequired().HasMaxLength(512).HasDefaultValue("");
            e.Property(x => x.Note).IsRequired().HasMaxLength(200).HasDefaultValue("");
        });

        b.Entity<IpEntry>(e =>
        {
            e.ToTable("IpEntry");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Uuid).IsUnique();
            e.HasIndex(x => x.Address);
            e.HasIndex(x => x.Status);
            e.Property(x => x.Address).HasMaxLength(255);
            e.Property(x => x.SocksUser).HasMaxLength(64);
            e.Property(x => x.SocksPass).HasMaxLength(128);
            e.Property(x => x.Uuid).IsRequired().HasMaxLength(64);
            e.Property(x => x.InboundPassword).HasMaxLength(64);
            e.Property(x => x.AppliedState).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.LastError).HasMaxLength(1024);
            e.Property(x => x.GroupName).HasMaxLength(64);
            e.Property(x => x.Carrier).HasMaxLength(16);
            e.HasIndex(x => x.GroupName);
            e.HasIndex(x => x.CustomerId);
        });

        b.Entity<Protocol>(e =>
        {
            e.ToTable("Protocol");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Code).IsUnique();
            e.Property(x => x.Code).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.DisplayName).IsRequired().HasMaxLength(64);
            e.Property(x => x.InboundTag).IsRequired().HasMaxLength(64);
            e.Property(x => x.LinkTemplate).IsRequired();
            e.Property(x => x.SettingsJson).HasDefaultValue("{}");
        });

        b.Entity<IpEntryProtocol>(e =>
        {
            e.ToTable("IpEntryProtocol");
            e.HasKey(x => new { x.IpEntryId, x.ProtocolId });
            e.Property(x => x.AppliedState).HasConversion<string>().HasMaxLength(16);
            e.HasOne(x => x.IpEntry).WithMany(x => x.Protocols)
                .HasForeignKey(x => x.IpEntryId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Protocol).WithMany()
                .HasForeignKey(x => x.ProtocolId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<GatewayConfig>().ToTable("GatewayConfig");

        b.Entity<SubscriptionToken>(e =>
        {
            e.ToTable("SubscriptionToken");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Token).IsUnique();
            e.HasIndex(x => x.IpEntryId);
            e.Property(x => x.Token).IsRequired().HasMaxLength(64);
            e.Property(x => x.Name).HasMaxLength(64);
        });

        b.Entity<EntryTrafficDaily>(e =>
        {
            e.ToTable("EntryTrafficDaily");
            e.HasKey(x => new { x.IpEntryId, x.Date });
            e.Ignore(x => x.TotalBytes);
            e.HasIndex(x => x.Date);
        });

        b.Entity<MetricsHour>(e =>
        {
            e.ToTable("MetricsHour");
            e.HasKey(x => new { x.IpEntryId, x.Hour });
            e.Ignore(x => x.TotalBytes);
            e.HasIndex(x => x.Hour);
        });

        b.Entity<PanelNotification>(e =>
        {
            e.ToTable("PanelNotification");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => x.ReadAt);
            e.Property(x => x.Kind).IsRequired().HasMaxLength(64);
            e.Property(x => x.Level).IsRequired().HasMaxLength(16);
            e.Property(x => x.Title).IsRequired().HasMaxLength(200);
            e.Property(x => x.Message).IsRequired().HasMaxLength(1000);
        });

        b.Entity<ProxyLogEvent>(e =>
        {
            e.ToTable("ProxyLogEvent");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => new { x.EntryId, x.CreatedAt });
            e.HasIndex(x => new { x.Source, x.CreatedAt });
            e.Property(x => x.Source).IsRequired().HasMaxLength(32);
            e.Property(x => x.Category).IsRequired().HasMaxLength(48);
            e.Property(x => x.Level).IsRequired().HasMaxLength(16);
            e.Property(x => x.EntryName).HasMaxLength(128);
            e.Property(x => x.ClientIp).HasMaxLength(64);
            e.Property(x => x.TargetHost).HasMaxLength(255);
            e.Property(x => x.InboundTag).HasMaxLength(64);
            e.Property(x => x.OutboundTag).HasMaxLength(64);
            e.Property(x => x.TlsInfo).HasMaxLength(160);
            e.Property(x => x.Message).IsRequired().HasMaxLength(400);
            e.Property(x => x.Detail).HasMaxLength(2000);
        });

        b.Entity<Customer>(e =>
        {
            e.ToTable("Customer");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Token).IsUnique();
            e.HasIndex(x => x.Name);
            e.Property(x => x.Name).IsRequired().HasMaxLength(64);
            e.Property(x => x.Note).HasMaxLength(256);
            e.Property(x => x.GroupName).HasMaxLength(32);
            e.Property(x => x.Token).IsRequired().HasMaxLength(64);
            e.Property(x => x.SelfServiceEnabled).HasDefaultValue(true);
            e.Property(x => x.PlanName).HasMaxLength(64);
        });

        b.Entity<ApiToken>(e =>
        {
            e.ToTable("ApiToken");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Token).IsUnique();
            e.Property(x => x.Name).IsRequired().HasMaxLength(64);
            e.Property(x => x.Token).IsRequired().HasMaxLength(64);
            e.Property(x => x.Scopes).IsRequired().HasMaxLength(128).HasDefaultValue("summary,nodes,customers,usage");
        });

        b.Entity<NodeSpeedSample>(e =>
        {
            e.ToTable("NodeSpeedSample");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.IpEntryId, x.At });
            e.HasIndex(x => x.At);
            e.Property(x => x.Error).HasMaxLength(200);
        });

        b.Entity<AuditLog>(e =>
        {
            e.ToTable("AuditLog");
            e.HasKey(x => x.Id);
            e.Property(x => x.Actor).HasMaxLength(64);
            e.Property(x => x.Action).HasMaxLength(64);
            e.Property(x => x.TargetType).HasMaxLength(32);
            e.Property(x => x.TargetName).HasMaxLength(128);
            e.Property(x => x.Detail).HasMaxLength(1024);
            e.Property(x => x.BeforeJson).HasMaxLength(4000);
            e.Property(x => x.AfterJson).HasMaxLength(4000);
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => new { x.TargetType, x.TargetId });
        });
    }
}
