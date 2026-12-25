namespace ExitLink.Infrastructure.Xray;

public readonly record struct DailyUsage(DateOnly Date, long EntryId, long UplinkBytes, long DownlinkBytes, DateTimeOffset UpdatedAt);

/// <summary>面板运行期间的每日增量。只保留有流量的节点，不记录源 IP 或连接历史。</summary>
public sealed class TrafficHistory
{
    public const int RetentionDays = 14;
    private readonly object _gate = new();
    private readonly Dictionary<DateOnly, Dictionary<long, DailyUsage>> _days = new();
    private XrayTrafficSnapshot _previous = XrayTrafficSnapshot.Empty;

    internal void Record(XrayTrafficSnapshot sample)
    {
        if (!sample.Available || sample.SampledAt is not { } time) return;
        var date = DateOnly.FromDateTime(time.LocalDateTime);
        lock (_gate)
        {
            if (_previous.SampledAt >= time) return;
            if (!_days.TryGetValue(date, out var day))
            {
                foreach (var expired in _days.Keys.Where(d => d <= date.AddDays(-RetentionDays)).ToArray())
                    _days.Remove(expired);
                _days[date] = day = new();
            }

            var restarted = sample.XrayUptimeSeconds < _previous.XrayUptimeSeconds;
            foreach (var (id, current) in sample.Entries)
            {
                var before = restarted ? default : _previous.Entries.GetValueOrDefault(id);
                var up = Delta(current.UplinkBytes, before.UplinkBytes);
                var down = Delta(current.DownlinkBytes, before.DownlinkBytes);
                if (up == 0 && down == 0) continue;
                var usage = day.GetValueOrDefault(id);
                day[id] = new(date, id, usage.UplinkBytes + up, usage.DownlinkBytes + down, time);
            }
            _previous = sample;
        }
    }

    internal void ResetBaseline()
    {
        lock (_gate) _previous = XrayTrafficSnapshot.Empty;
    }

    private static long Delta(long current, long previous) => current >= previous ? current - previous : current;

    public DailyUsage[] Read(DateOnly from, DateOnly to)
    {
        lock (_gate)
            return _days.Where(x => x.Key >= from && x.Key <= to).SelectMany(x => x.Value.Values).ToArray();
    }
}
