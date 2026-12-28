using System.Collections.Concurrent;

namespace ExitLink.Web.Services;

/// <summary>
/// 登录失败限速：同一用户名（含来源 IP）连续失败 5 次锁 10 分钟。
/// 进程内计数，重启后清零，够用且不引入新表。
/// </summary>
public sealed class LoginThrottle
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan Lockout = TimeSpan.FromMinutes(10);

    private sealed record State(int Failures, DateTime LockedUntil, DateTime LastFailureAt);
    private readonly ConcurrentDictionary<string, State> _states = new(StringComparer.OrdinalIgnoreCase);

    public static string Key(string? username, string? ip) => $"{username?.Trim().ToLowerInvariant()}@{ip}";

    /// <summary>剩余锁定时间；未锁定返回 null。</summary>
    public TimeSpan? LockedFor(string key, DateTime now)
    {
        if (!_states.TryGetValue(key, out var state)) return null;
        if (state.LockedUntil <= now)
        {
            if (now - state.LastFailureAt > Lockout) _states.TryRemove(key, out _);
            return null;
        }
        return state.LockedUntil - now;
    }

    public void RegisterFailure(string key, DateTime now)
    {
        var state = _states.AddOrUpdate(key,
            _ => new State(1, DateTime.MinValue, now),
            (_, old) =>
            {
                var failures = old.LockedUntil > now ? old.Failures : old.Failures + 1;
                if (old.LockedUntil > now) failures = old.Failures; // 锁定期间不再累加
                var lockedUntil = failures >= MaxFailures ? now.Add(Lockout) : DateTime.MinValue;
                return new State(failures, lockedUntil, now);
            });
        if (state.Failures >= MaxFailures && state.LockedUntil <= now)
            _states[key] = state with { LockedUntil = now.Add(Lockout) };
    }

    public void Reset(string key) => _states.TryRemove(key, out _);
}
