using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Application.IpStore;

/// <summary>客户侧看到的库存：只到 C 段，永不含 D 段（主机位）。</summary>
public sealed record CidrStock(string Cidr, string IpType, string IpTypeLabel, string Region, string Operator,
    int Total, int Available);

public sealed record MyIpView(long Id, string Address, string IpType, string IpTypeLabel, string Cidr, string Region,
    string Operator, DateTime? ExpiresAt, int Port, string? Username, string? Password);

public sealed record OrderView(long Id, string OrderNo, string ProductName, string IpType, string IpTypeLabel,
    int Qty, int Months, decimal Amount, string Status, string StatusLabel, string Mode, string? RequestedCidr,
    DateTime CreatedAt, DateTime? ExpiresAt, string? FailReason, List<string> Addresses);

public sealed record AdminIpView(long Id, string Address, string Cidr, string Region, string Operator, int Status,
    string StatusLabel, string? CustomerName, DateTime? ExpiresAt, int Port);

public sealed record CatalogItem(long ProductId, string Name, string IpType, string IpTypeLabel, string? Region,
    string Billing, int PriceCents, int MinQty, int MaxQty, int Months, int BandwidthMbps, int Concurrency,
    bool InstantDelivery, string? Description, int StockAvailable);

public interface IIpStoreService
{
    Task<List<CatalogItem>> CatalogAsync(CancellationToken ct = default);
    Task<List<CidrStock>> CidrStockAsync(string? ipType, string? region, CancellationToken ct = default);
    Task<List<MyIpView>> MyIpsAsync(long customerId, CancellationToken ct = default);
    Task<List<OrderView>> MyOrdersAsync(long customerId, CancellationToken ct = default);

    Task<(bool Ok, string? Error, IpOrder? Order)> CreateOrderAsync(long accountId, long customerId, long productId,
        int qty, int months, string mode, string? requestedCidr, CancellationToken ct = default);
    Task<(bool Ok, string? Error)> ConfirmPaidAsync(long orderId, string actor, CancellationToken ct = default);
    Task<(bool Ok, string? Error)> CancelOrderAsync(long orderId, string actor, CancellationToken ct = default);
    Task<(bool Ok, string? Error)> RenewAsync(long orderId, long customerId, int months, CancellationToken ct = default);

    Task<(long? AccountId, string? Error)> RegisterAsync(string email, string password, string? displayName,
        string? phone, CancellationToken ct = default);
    Task<(long? AccountId, string? Error)> AuthenticateAsync(string email, string password, CancellationToken ct = default);
    Task<PortalAccount?> FindAccountAsync(long accountId, CancellationToken ct = default);

    // === 后台 ===
    Task<List<IpSegment>> SegmentsAsync(CancellationToken ct = default);
    Task<(bool Ok, string? Error)> UpsertSegmentAsync(long? id, string cidr, string ipType, string region,
        string operatorName, string? asn, string? note, bool enabled, CancellationToken ct = default);
    Task<(int Added, int Skipped, string? Error)> ImportIpsAsync(long segmentId, string text, int port,
        CancellationToken ct = default);
    Task<List<AdminIpView>> AdminStockAsync(string? cidr, string? ipType, int? status, string? keyword,
        int take, CancellationToken ct = default);
    Task<(bool Ok, string? Error)> SetIpStatusAsync(long ipId, int status, string actor, CancellationToken ct = default);
    Task<List<OrderView>> AdminOrdersAsync(string? status, CancellationToken ct = default);
    Task<List<(long Id, string Email, string? Name, string CustomerName, bool Enabled, DateTime CreatedAt, int IpCount)>>
        AccountsAsync(CancellationToken ct = default);
    Task<(bool Ok, string? Error)> SetAccountEnabledAsync(long accountId, bool enabled, CancellationToken ct = default);
}

public class IpStoreService(IDbContextFactory<AppDbContext> dbf) : IIpStoreService
{
    // ---------------------------------------------------------------- 客户目录

    public async Task<List<CatalogItem>> CatalogAsync(CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var products = await db.IpProducts.AsNoTracking().Where(p => p.Enabled)
            .OrderBy(p => p.Sort).ThenBy(p => p.Id).ToListAsync(ct);
        var segments = await db.IpSegments.AsNoTracking().Where(s => s.Enabled).ToListAsync(ct);
        var stock = await db.IpStockIps.AsNoTracking().Where(i => i.Status == IpStockStatus.Available)
            .GroupBy(i => i.SegmentId).Select(g => new { SegmentId = g.Key, Count = g.Count() }).ToListAsync(ct);
        var bySeg = stock.ToDictionary(x => x.SegmentId, x => x.Count);

        return products.Select(p =>
        {
            var avail = segments.Where(s => s.IpType == p.IpType
                                            && (string.IsNullOrEmpty(p.Region) || s.Region == p.Region))
                .Sum(s => bySeg.GetValueOrDefault(s.Id));
            return new CatalogItem(p.Id, p.Name, p.IpType, IpStockTypes.Label(p.IpType), p.Region, p.Billing,
                p.PriceCents, p.MinQty, p.MaxQty, p.Months, p.BandwidthMbps, p.Concurrency, p.InstantDelivery,
                p.Description, avail);
        }).ToList();
    }

    public async Task<List<CidrStock>> CidrStockAsync(string? ipType, string? region, CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var q = from s in db.IpSegments.AsNoTracking()
                where s.Enabled
                select s;
        if (!string.IsNullOrEmpty(ipType)) q = q.Where(s => s.IpType == ipType);
        if (!string.IsNullOrEmpty(region)) q = q.Where(s => s.Region == region);
        var segs = await q.OrderBy(s => s.Region).ThenBy(s => s.Cidr).ToListAsync(ct);
        var ids = segs.Select(s => s.Id).ToArray();
        var counts = await db.IpStockIps.AsNoTracking().Where(i => ids.Contains(i.SegmentId))
            .GroupBy(i => new { i.SegmentId, i.Status })
            .Select(g => new { g.Key.SegmentId, g.Key.Status, Count = g.Count() }).ToListAsync(ct);
        return segs.Select(s =>
        {
            var total = counts.Where(c => c.SegmentId == s.Id && c.Status != IpStockStatus.Disabled).Sum(c => c.Count);
            var avail = counts.Where(c => c.SegmentId == s.Id && c.Status == IpStockStatus.Available).Sum(c => c.Count);
            // 只输出 C 段；D 段（主机位）不会出现在任何客户可见的响应里。
            return new CidrStock(s.Cidr, s.IpType, IpStockTypes.Label(s.IpType), s.Region, s.Operator, total, avail);
        }).ToList();
    }

    public async Task<List<MyIpView>> MyIpsAsync(long customerId, CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var rows = await (from i in db.IpStockIps.AsNoTracking()
                          join s in db.IpSegments.AsNoTracking() on i.SegmentId equals s.Id
                          where i.CustomerId == customerId && i.Status == IpStockStatus.Sold
                          orderby s.Region, i.Address
                          select new { i, s }).ToListAsync(ct);
        return rows.Select(x => new MyIpView(x.i.Id, x.i.Address, x.s.IpType, IpStockTypes.Label(x.s.IpType),
            x.s.Cidr, x.s.Region, x.s.Operator, x.i.ExpiresAt, x.i.Port, x.i.Username, x.i.Password)).ToList();
    }

    public async Task<List<OrderView>> MyOrdersAsync(long customerId, CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await OrderViewsAsync(db, o => o.CustomerId == customerId, ct);
    }

    private static async Task<List<OrderView>> OrderViewsAsync(AppDbContext db, System.Linq.Expressions.Expression<Func<IpOrder, bool>> where, CancellationToken ct)
    {
        var orders = await db.IpOrders.AsNoTracking().Where(where).OrderByDescending(o => o.Id).Take(200).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToArray();
        var items = await db.IpOrderItems.AsNoTracking().Where(i => ids.Contains(i.OrderId)).ToListAsync(ct);
        var products = await db.IpProducts.AsNoTracking().Select(p => new { p.Id, p.Name }).ToListAsync(ct);
        return orders.Select(o => new OrderView(o.Id, o.OrderNo,
            products.FirstOrDefault(p => p.Id == o.ProductId)?.Name ?? "IP 产品",
            o.IpType, IpStockTypes.Label(o.IpType), o.Qty, o.Months, o.AmountCents / 100m, o.Status,
            IpOrderStatus.Label(o.Status), o.Mode, o.RequestedCidr, o.CreatedAt, o.ExpiresAt, o.FailReason,
            items.Where(i => i.OrderId == o.Id).Select(i => i.Address).ToList())).ToList();
    }

    // ---------------------------------------------------------------- 下单 / 开通

    public async Task<(bool Ok, string? Error, IpOrder? Order)> CreateOrderAsync(long accountId, long customerId,
        long productId, int qty, int months, string mode, string? requestedCidr, CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var product = await db.IpProducts.AsNoTracking().FirstOrDefaultAsync(p => p.Id == productId && p.Enabled, ct);
        if (product is null) return (false, "商品不存在或已下架", null);
        qty = Math.Clamp(qty, Math.Max(1, product.MinQty), Math.Max(product.MinQty, product.MaxQty));
        months = Math.Clamp(months, 1, 36);
        mode = mode == "cidr" ? "cidr" : "auto";

        string? cidr = null;
        if (mode == "cidr")
        {
            if (string.IsNullOrWhiteSpace(requestedCidr)) return (false, "请填写要指定的 C 段，例如 45.1.0.0/24", null);
            if (!TryNormalizeCidr(requestedCidr, out cidr, out var cidrError)) return (false, cidrError, null);
            var seg = await db.IpSegments.AsNoTracking().FirstOrDefaultAsync(s => s.Cidr == cidr && s.Enabled, ct);
            if (seg is null) return (false, "这个 C 段不在可售范围里", null);
            if (seg.IpType != product.IpType)
                return (false, $"该段是{IpStockTypes.Label(seg.IpType)}，与所选商品类型不一致", null);
        }

        var avail = await AvailableCountAsync(db, product, cidr, ct);
        if (avail < qty) return (false, $"库存不足：当前可分配 {avail} 个，需要 {qty} 个", null);

        var order = new IpOrder
        {
            OrderNo = NewOrderNo(),
            AccountId = accountId,
            CustomerId = customerId,
            ProductId = product.Id,
            IpType = product.IpType,
            Region = product.Region,
            Qty = qty,
            Months = months,
            UnitPriceCents = product.PriceCents,
            AmountCents = product.PriceCents * qty * (product.Billing == "per_gb" ? 1 : months),
            Mode = mode,
            RequestedCidr = cidr,
            Status = product.InstantDelivery ? IpOrderStatus.Paid : IpOrderStatus.Pending,
            CreatedAt = DateTime.UtcNow
        };
        db.IpOrders.Add(order);
        await db.SaveChangesAsync(ct);

        if (!product.InstantDelivery) return (true, null, order);
        var (ok, error) = await ProvisionLockedAsync(order.Id, "system", ct);
        await db.Entry(order).ReloadAsync(ct);
        return (ok, error, order);
    }

    private static async Task<int> AvailableCountAsync(AppDbContext db, IpProduct product, string? cidr, CancellationToken ct)
    {
        var segQuery = db.IpSegments.AsNoTracking().Where(s => s.Enabled && s.IpType == product.IpType);
        if (!string.IsNullOrEmpty(product.Region)) segQuery = segQuery.Where(s => s.Region == product.Region);
        if (!string.IsNullOrEmpty(cidr)) segQuery = segQuery.Where(s => s.Cidr == cidr);
        var segIds = await segQuery.Select(s => s.Id).ToListAsync(ct);
        if (segIds.Count == 0) return 0;
        return await db.IpStockIps.AsNoTracking()
            .CountAsync(i => segIds.Contains(i.SegmentId) && i.Status == IpStockStatus.Available, ct);
    }

    /// <summary>确认收款后开通：真正分配 IP。整个过程在一个事务里，逐条条件更新防并发超卖。</summary>
    public async Task<(bool Ok, string? Error)> ConfirmPaidAsync(long orderId, string actor, CancellationToken ct = default)
        => await ProvisionLockedAsync(orderId, actor, ct);

    private async Task<(bool Ok, string? Error)> ProvisionLockedAsync(long orderId, string actor, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var order = await db.IpOrders.FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null) return (false, "订单不存在");
        if (order.Status == IpOrderStatus.Active) return (false, "订单已经开通过了");
        if (order.Status == IpOrderStatus.Cancelled) return (false, "订单已取消");

        var product = await db.IpProducts.AsNoTracking().FirstOrDefaultAsync(p => p.Id == order.ProductId, ct);
        if (product is null) return (false, "商品已删除");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            var segQuery = db.IpSegments.AsNoTracking().Where(s => s.Enabled && s.IpType == order.IpType);
            if (!string.IsNullOrEmpty(product.Region)) segQuery = segQuery.Where(s => s.Region == product.Region);
            if (order.Mode == "cidr" && !string.IsNullOrEmpty(order.RequestedCidr))
                segQuery = segQuery.Where(s => s.Cidr == order.RequestedCidr);
            var segIds = await segQuery.Select(s => s.Id).ToListAsync(ct);

            var candidates = await db.IpStockIps.AsNoTracking()
                .Where(i => segIds.Contains(i.SegmentId) && i.Status == IpStockStatus.Available)
                .OrderBy(i => i.Id).Take(order.Qty).Select(i => new { i.Id, i.Address, i.SegmentId })
                .ToListAsync(ct);
            if (candidates.Count < order.Qty)
            {
                order.Status = IpOrderStatus.Short;
                order.FailReason = $"库存不足：需要 {order.Qty} 个，实际可分配 {candidates.Count} 个";
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return (false, order.FailReason);
            }

            var now = DateTime.UtcNow;
            var expires = order.Months > 0 ? now.AddDays(30 * order.Months) : (DateTime?)null;
            var moved = 0;
            foreach (var c in candidates)
            {
                // 每个 IP 一套独立凭证：一个账号在多个 IP 上复用，泄露一处会连坐。
                var username = $"sq{order.CustomerId:D4}{c.Id:D3}";
                var password = RandomToken(12);
                // 条件更新：只有仍然是「可售」的才抢到，抢不到说明被别人先买走，整单回滚。
                var affected = await db.Database.ExecuteSqlRawAsync(
                    """
                    UPDATE IpStockIp
                       SET Status = {0}, CustomerId = {1}, OrderId = {2}, SoldAt = {3}, ExpiresAt = {4},
                           Username = {5}, Password = {6}, UpdatedAt = {3}
                     WHERE Id = {7} AND Status = 0
                    """,
                    [IpStockStatus.Sold, order.CustomerId, order.Id, now, expires ?? (object)DBNull.Value,
                     username, password, c.Id], ct);
                if (affected != 1) throw new InvalidOperationException("IP 已被其他订单占用，请重试");
                db.IpOrderItems.Add(new IpOrderItem
                {
                    OrderId = order.Id, IpStockIpId = c.Id, Address = c.Address, ExpiresAt = expires,
                    PriceCents = order.UnitPriceCents
                });
                moved++;
            }

            order.Status = IpOrderStatus.Active;
            order.PaidAt ??= now;
            order.ProvisionedAt = now;
            order.ExpiresAt = expires;
            order.FailReason = null;
            await db.SaveChangesAsync(ct);
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO AuditLog (Actor, Action, TargetType, TargetId, TargetName, Detail, CreatedAt) VALUES ({0},{1},{2},{3},{4},{5},{6})",
                [actor, "ip-order.provision", "IpOrder", order.Id, order.OrderNo,
                 $"分配 {moved} 个 {IpStockTypes.Label(order.IpType)} IP", now], ct);
            await tx.CommitAsync(ct);
            return (true, null);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            order.Status = IpOrderStatus.Short;
            order.FailReason = ex.Message.Length > 200 ? ex.Message[..200] : ex.Message;
            await db.SaveChangesAsync(ct);
            return (false, order.FailReason);
        }
    }

    public async Task<(bool Ok, string? Error)> CancelOrderAsync(long orderId, string actor, CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var order = await db.IpOrders.FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null) return (false, "订单不存在");
        if (order.Status == IpOrderStatus.Active) return (false, "已开通的订单请走退订流程，不能直接取消");
        order.Status = IpOrderStatus.Cancelled;
        await db.SaveChangesAsync(ct);
        return (true, null);
    }

    public async Task<(bool Ok, string? Error)> RenewAsync(long orderId, long customerId, int months, CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var order = await db.IpOrders.FirstOrDefaultAsync(o => o.Id == orderId && o.CustomerId == customerId, ct);
        if (order is null) return (false, "订单不存在");
        if (order.Status != IpOrderStatus.Active) return (false, "只有已开通的订单可以续费");
        months = Math.Clamp(months, 1, 36);
        var baseDate = order.ExpiresAt is { } e && e > DateTime.UtcNow ? e : DateTime.UtcNow;
        var next = baseDate.AddDays(30 * months);
        order.ExpiresAt = next;
        await db.IpOrderItems.Where(i => i.OrderId == orderId)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.ExpiresAt, next), ct);
        await db.IpStockIps.Where(i => i.OrderId == orderId)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.ExpiresAt, next), ct);
        await db.SaveChangesAsync(ct);
        return (true, null);
    }

    // ---------------------------------------------------------------- 账号

    public async Task<(long? AccountId, string? Error)> RegisterAsync(string email, string password,
        string? displayName, string? phone, CancellationToken ct = default)
    {
        email = (email ?? "").Trim().ToLowerInvariant();
        if (!IsEmail(email)) return (null, "邮箱格式不对");
        if (string.IsNullOrEmpty(password) || password.Length < 8) return (null, "密码至少 8 位");
        if (password.Length > 64) return (null, "密码太长");
        await using var db = await dbf.CreateDbContextAsync(ct);
        if (await db.PortalAccounts.AnyAsync(a => a.Email == email, ct)) return (null, "这个邮箱已经注册过了");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var customer = new Customer
        {
            Name = string.IsNullOrWhiteSpace(displayName) ? email.Split('@')[0] : displayName!.Trim()[..Math.Min(displayName.Trim().Length, 32)],
            GroupName = "门户自助",
            Token = RandomToken(12),
            Enabled = true,
            SelfServiceEnabled = true,
            Note = "官网注册",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        db.Customers.Add(customer);
        await db.SaveChangesAsync(ct);
        var account = new PortalAccount
        {
            CustomerId = customer.Id,
            Email = email,
            Phone = string.IsNullOrWhiteSpace(phone) ? null : phone.Trim(),
            DisplayName = customer.Name,
            PasswordHash = HashPassword(password),
            Enabled = true
        };
        db.PortalAccounts.Add(account);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (account.Id, null);
    }

    public async Task<(long? AccountId, string? Error)> AuthenticateAsync(string email, string password, CancellationToken ct = default)
    {
        email = (email ?? "").Trim().ToLowerInvariant();
        await using var db = await dbf.CreateDbContextAsync(ct);
        var account = await db.PortalAccounts.FirstOrDefaultAsync(a => a.Email == email, ct);
        if (account is null || !VerifyPassword(password, account.PasswordHash)) return (null, "邮箱或密码不对");
        if (!account.Enabled) return (null, "账号已停用，请联系客服");
        account.LastLoginAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return (account.Id, null);
    }

    public async Task<PortalAccount?> FindAccountAsync(long accountId, CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.PortalAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId, ct);
    }

    // ---------------------------------------------------------------- 后台：段与库存

    public async Task<List<IpSegment>> SegmentsAsync(CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.IpSegments.AsNoTracking().OrderBy(s => s.Region).ThenBy(s => s.Cidr).ToListAsync(ct);
    }

    public async Task<(bool Ok, string? Error)> UpsertSegmentAsync(long? id, string cidr, string ipType, string region,
        string operatorName, string? asn, string? note, bool enabled, CancellationToken ct = default)
    {
        if (!TryNormalizeCidr(cidr, out var normalized, out var error)) return (false, error);
        if (Array.IndexOf(IpStockTypes.All.Select(x => x.Key).ToArray(), ipType) < 0) return (false, "类型不对");
        if (string.IsNullOrWhiteSpace(region)) return (false, "请填区域");
        await using var db = await dbf.CreateDbContextAsync(ct);
        if (await db.IpSegments.AnyAsync(s => s.Cidr == normalized && s.Id != (id ?? 0), ct))
            return (false, "这个 C 段已经建过了");
        IpSegment seg;
        if (id is { } sid)
        {
            seg = await db.IpSegments.FirstOrDefaultAsync(s => s.Id == sid, ct) ?? throw new InvalidOperationException();
        }
        else
        {
            seg = new IpSegment { CreatedAt = DateTime.UtcNow };
            db.IpSegments.Add(seg);
        }
        seg.Cidr = normalized;
        seg.IpType = ipType;
        seg.Region = region.Trim();
        seg.Operator = (operatorName ?? "").Trim();
        seg.Asn = string.IsNullOrWhiteSpace(asn) ? null : asn.Trim();
        seg.Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        seg.Enabled = enabled;
        await db.SaveChangesAsync(ct);
        return (true, null);
    }

    /// <summary>批量导入：支持逐行 IP、a-b 区间、或整段（只写到 C 段）。已存在的跳过。</summary>
    public async Task<(int Added, int Skipped, string? Error)> ImportIpsAsync(long segmentId, string text, int port,
        CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var seg = await db.IpSegments.AsNoTracking().FirstOrDefaultAsync(s => s.Id == segmentId, ct);
        if (seg is null) return (0, 0, "段不存在");
        if (!TryNormalizeCidr(seg.Cidr, out var cidr, out _)) return (0, 0, "段地址异常");
        var prefix = cidr.Split('/')[0].Split('.')[0..3];
        var lines = (text ?? "").Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) return (0, 0, "没有可导入的内容");
        if (lines.Length > 4096) return (0, 0, "一次最多导入 4096 行");

        var existing = await db.IpStockIps.Where(i => i.SegmentId == segmentId).Select(i => i.Address)
            .ToListAsync(ct);
        var have = existing.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var toAdd = new List<IpStockIp>();
        var skipped = 0;
        foreach (var line in lines)
        {
            foreach (var ip in Expand(line, prefix))
            {
                if (!IPAddress.TryParse(ip, out var addr) || addr.AddressFamily != AddressFamily.InterNetwork) { skipped++; continue; }
                var s = addr.ToString();
                if (!s.StartsWith(string.Join('.', prefix) + ".", StringComparison.Ordinal)) { skipped++; continue; }
                if (!have.Add(s)) { skipped++; continue; }
                toAdd.Add(new IpStockIp { SegmentId = segmentId, Address = s, Port = port });
            }
        }
        if (toAdd.Count == 0) return (0, skipped, skipped > 0 ? "全部重复或不在该段内" : "没有有效 IP");
        db.IpStockIps.AddRange(toAdd);
        await db.SaveChangesAsync(ct);
        return (toAdd.Count, skipped, null);
    }

    private static IEnumerable<string> Expand(string line, string[] prefix)
    {
        line = line.Trim();
        if (line.Length == 0) yield break;
        // 45.1.0.10-45.1.0.20 或 45.1.0.10-20
        if (line.Contains('-'))
        {
            var parts = line.Split('-', 2, StringSplitOptions.TrimEntries);
            var start = parts[0];
            var end = parts[1];
            if (!end.Contains('.')) end = string.Join('.', prefix) + "." + end;
            if (IPAddress.TryParse(start, out var a) && IPAddress.TryParse(end, out var b))
            {
                var x = ToUInt(a); var y = ToUInt(b);
                if (y >= x && y - x <= 4096)
                {
                    for (var v = x; v <= y; v++) yield return FromUInt(v).ToString();
                    yield break;
                }
            }
            yield break;
        }
        if (line.EndsWith("/24") || line.EndsWith(".0/24")) yield break; // 整段交给区间导入
        yield return line;
    }

    public async Task<List<AdminIpView>> AdminStockAsync(string? cidr, string? ipType, int? status, string? keyword,
        int take, CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var q = from i in db.IpStockIps.AsNoTracking()
                join s in db.IpSegments.AsNoTracking() on i.SegmentId equals s.Id
                select new { i, s };
        if (!string.IsNullOrWhiteSpace(cidr)) q = q.Where(x => x.s.Cidr == cidr);
        if (!string.IsNullOrWhiteSpace(ipType)) q = q.Where(x => x.s.IpType == ipType);
        if (status is { } st) q = q.Where(x => x.i.Status == st);
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var k = keyword.Trim();
            q = q.Where(x => x.i.Address.Contains(k) || x.s.Region.Contains(k));
        }
        var rows = await q.OrderBy(x => x.s.Cidr).ThenBy(x => x.i.Address).Take(Math.Clamp(take, 50, 1000))
            .ToListAsync(ct);
        var custIds = rows.Where(x => x.i.CustomerId is not null).Select(x => x.i.CustomerId!.Value).Distinct().ToArray();
        var names = await db.Customers.AsNoTracking().Where(c => custIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Name }).ToListAsync(ct);
        return rows.Select(x => new AdminIpView(x.i.Id, x.i.Address, x.s.Cidr, x.s.Region, x.s.Operator,
            x.i.Status, IpStockStatus.Label(x.i.Status),
            names.FirstOrDefault(n => n.Id == x.i.CustomerId)?.Name, x.i.ExpiresAt, x.i.Port)).ToList();
    }

    public async Task<(bool Ok, string? Error)> SetIpStatusAsync(long ipId, int status, string actor, CancellationToken ct = default)
    {
        if (status is not (IpStockStatus.Available or IpStockStatus.Disabled or IpStockStatus.Sold))
            return (false, "状态不合法");
        await using var db = await dbf.CreateDbContextAsync(ct);
        var ip = await db.IpStockIps.FirstOrDefaultAsync(i => i.Id == ipId, ct);
        if (ip is null) return (false, "IP 不存在");
        if (ip.Status == IpStockStatus.Sold && status == IpStockStatus.Available)
        {
            ip.CustomerId = null;
            ip.OrderId = null;
            ip.SoldAt = null;
            ip.ExpiresAt = null;
            ip.Username = null;
            ip.Password = null;
        }
        ip.Status = status;
        ip.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return (true, null);
    }

    public async Task<List<OrderView>> AdminOrdersAsync(string? status, CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await OrderViewsAsync(db, o => string.IsNullOrEmpty(status) || o.Status == status, ct);
    }

    public async Task<List<(long Id, string Email, string? Name, string CustomerName, bool Enabled, DateTime CreatedAt, int IpCount)>>
        AccountsAsync(CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var accounts = await db.PortalAccounts.AsNoTracking().OrderByDescending(a => a.Id).ToListAsync(ct);
        var custIds = accounts.Select(a => a.CustomerId).ToArray();
        var customers = await db.Customers.AsNoTracking().Where(c => custIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Name }).ToListAsync(ct);
        var ipCounts = await db.IpStockIps.AsNoTracking().Where(i => i.Status == IpStockStatus.Sold)
            .GroupBy(i => i.CustomerId!.Value).Select(g => new { CustomerId = g.Key, Count = g.Count() }).ToListAsync(ct);
        return accounts.Select(a => (a.Id, a.Email, a.DisplayName,
            customers.FirstOrDefault(c => c.Id == a.CustomerId)?.Name ?? "-", a.Enabled, a.CreatedAt,
            ipCounts.FirstOrDefault(x => x.CustomerId == a.CustomerId)?.Count ?? 0)).ToList();
    }

    public async Task<(bool Ok, string? Error)> SetAccountEnabledAsync(long accountId, bool enabled, CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var a = await db.PortalAccounts.FirstOrDefaultAsync(x => x.Id == accountId, ct);
        if (a is null) return (false, "账号不存在");
        a.Enabled = enabled;
        await db.SaveChangesAsync(ct);
        return (true, null);
    }

    // ---------------------------------------------------------------- 工具

    public static bool TryNormalizeCidr(string? input, out string cidr, out string? error)
    {
        cidr = "";
        error = null;
        var raw = (input ?? "").Trim().ToLowerInvariant()
            .Replace(" ", "")
            .Replace("x", "0").Replace("*", "0");
        if (raw.EndsWith("/24")) raw = raw[..^3];
        if (raw.EndsWith(".0") && raw.Count(c => c == '.') == 3) { /* 45.1.0.0 */ }
        var parts = raw.Split('.');
        if (parts.Length < 3) { error = "请按 C 段填写，例如 45.1.0.0/24"; return false; }
        if (parts.Length == 3) raw += ".0";
        if (!IPAddress.TryParse(raw, out var addr) || addr.AddressFamily != AddressFamily.InterNetwork)
        {
            error = "IP 段格式不对";
            return false;
        }
        var b = addr.GetAddressBytes();
        cidr = $"{b[0]}.{b[1]}.{b[2]}.0/24";
        return true;
    }

    private static uint ToUInt(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    private static IPAddress FromUInt(uint v)
        => new(new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v });

    private static bool IsEmail(string s)
        => s.Length is >= 5 and <= 128 && s.Count(c => c == '@') == 1
           && s.Split('@')[1].Contains('.') && !s.Contains(' ');

    public static string RandomToken(int bytes)
        => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    // PBKDF2-SHA256，210k 轮，格式：pbkdf2$210000$salt$hash
    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 210_000, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2$210000${Convert.ToBase64String(salt)}${Convert.ToBase64String(key)}";
    }

    public static bool VerifyPassword(string password, string stored)
    {
        var parts = (stored ?? "").Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2") return false;
        if (!int.TryParse(parts[1], out var iter)) return false;
        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password ?? ""), salt, iter,
                HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch { return false; }
    }

    private static string NewOrderNo()
        => "SQ" + DateTime.UtcNow.ToString("yyyyMMdd") + RandomNumberGenerator.GetInt32(100000, 999999);
}
