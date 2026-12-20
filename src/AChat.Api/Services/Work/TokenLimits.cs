namespace AChat.Api.Services;

/// <summary>
/// Splits an over-long list into chunks that fit an input budget, for the background passes
/// (consolidation, §2.4; summary, §5.3). A context-length error or a truncated answer is
/// deterministic — the same request fails again — so callers shrink the input once and
/// otherwise fail permanently (§12b).
/// </summary>
public static class TokenLimits
{
    /// <summary>
    /// Splits <paramref name="items"/> (kept in order — callers pass oldest first) into chunks whose
    /// estimated tokens (item text + <paramref name="perItemOverhead"/>) each fit
    /// <paramref name="budgetTokens"/>. An item larger than the budget goes in a chunk of its own
    /// (the caller treats that as unfittable). A non-positive budget yields no chunks.
    /// </summary>
    public static List<List<T>> Chunk<T>(IReadOnlyList<T> items, Func<T, int> tokens, int budgetTokens, int perItemOverhead = 2)
    {
        var chunks = new List<List<T>>();
        if (budgetTokens <= 0) return chunks;
        var cur = new List<T>();
        var used = 0;
        foreach (var item in items)
        {
            var t = tokens(item) + perItemOverhead;
            if (cur.Count > 0 && used + t > budgetTokens)
            {
                chunks.Add(cur);
                cur = [];
                used = 0;
            }
            cur.Add(item);
            used += t;
        }
        if (cur.Count > 0) chunks.Add(cur);
        return chunks;
    }
}
