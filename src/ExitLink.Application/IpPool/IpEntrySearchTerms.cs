using System.Net;
using System.Net.Sockets;

namespace ExitLink.Application.IpPool;

/// <summary>
/// 出口节点列表的批量搜索词（高级筛选）：一行一个，也可以用逗号、分号、空格或 Tab 分隔，忽略大小写去重。
/// IP 只按出口 IP 精确匹配；其他词按出口地址、备注、上游账号包含该词匹配。
/// </summary>
public sealed class IpEntrySearchTerms
{
    /// <summary>去重后最多按多少个词查询，超出的部分忽略。</summary>
    public const int MaxTerms = 1000;

    private static readonly char[] Separators = [',', ';', '\r', '\n', '\t', ' '];

    private readonly Dictionary<string, int> _ipRanks = new(StringComparer.Ordinal);
    private readonly (string Term, int Rank)[] _keywordRanks;

    private IpEntrySearchTerms(IReadOnlyList<string> terms)
    {
        Count = terms.Count;
        var ips = new List<string>();
        var keywords = new List<(string Term, int Rank)>();
        for (var i = 0; i < terms.Count; i++)
        {
            if (IsIpTerm(terms[i]))
            {
                ips.Add(terms[i]);
                _ipRanks[terms[i]] = i;
            }
            else
            {
                keywords.Add((terms[i], i));
            }
        }

        Ips = ips.ToArray();
        Keywords = keywords.Select(k => k.Term).ToArray();
        _keywordRanks = keywords.ToArray();
    }

    /// <summary>参与查询的词数，已截到 <see cref="MaxTerms"/>。</summary>
    internal int Count { get; }

    /// <summary>只按出口 IP 精确匹配的词。</summary>
    internal string[] Ips { get; }

    /// <summary>按出口地址、备注、账号匹配的词。</summary>
    internal string[] Keywords { get; }

    /// <summary>拆分并去重，不截断；界面用它判断有没有超过 <see cref="MaxTerms"/>。</summary>
    public static string[] Split(string? search)
        => string.IsNullOrWhiteSpace(search)
            ? []
            : search.Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

    internal static IpEntrySearchTerms Parse(string? search)
        => new(Split(search).Take(MaxTerms).ToArray());

    /// <summary>
    /// 第一个命中的词在输入里的位置，结果按它排序，保持粘贴顺序。
    /// 匹配规则要和 SQL 一致：SQLite 的 = 和 instr 都区分大小写，这里统一用 Ordinal。
    /// </summary>
    internal int RankOf(IpEntrySearchCandidate candidate)
    {
        var rank = _ipRanks.TryGetValue(candidate.Address, out var ipRank) ? ipRank : Count;
        foreach (var (term, keywordRank) in _keywordRanks)
        {
            if (keywordRank >= rank) break;
            if (MatchesKeyword(candidate, term)) return keywordRank;
        }

        return rank;
    }

    private static bool MatchesKeyword(IpEntrySearchCandidate candidate, string term)
        => ContainsOrdinal(candidate.Address, term)
           || ContainsOrdinal(candidate.Remark, term)
           || ContainsOrdinal(candidate.SocksUser, term);

    private static bool ContainsOrdinal(string? value, string term)
        => value is not null && value.Contains(term, StringComparison.Ordinal);

    private static bool IsIpTerm(string term)
        => IsStrictIpv4(term)
           || (term.Contains(':') && IPAddress.TryParse(term, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6);

    private static bool IsStrictIpv4(string term)
    {
        var parts = term.Split('.');
        if (parts.Length != 4) return false;

        foreach (var part in parts)
        {
            if (part.Length is 0 or > 3 || !part.All(char.IsDigit)) return false;
            if (!int.TryParse(part, out var value) || value > 255) return false;
        }

        return true;
    }
}

/// <summary>多词搜索排序用的几个文本字段，排序时不用把整行和协议都查出来。</summary>
internal sealed record IpEntrySearchCandidate(
    long Id,
    string Address,
    string? Remark,
    string? SocksUser,
    bool LocalDirect = false);
