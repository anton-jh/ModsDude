namespace ModsDude.Server.Persistence.Extensions;

/// <summary>One page of a listing read by keyset, and whether more rows follow its last one.</summary>
public sealed record KeysetPage<T>(IReadOnlyList<T> Items, bool HasMore)
{
    /// <summary>Cuts a read of <c>limit + 1</c> rows down to the page. The extra row only says that more follow.</summary>
    public static KeysetPage<T> From(List<T> rows, int limit)
    {
        var hasMore = rows.Count > limit;

        if (hasMore)
        {
            rows.RemoveRange(limit, rows.Count - limit);
        }

        return new KeysetPage<T>(rows, hasMore);
    }
}
