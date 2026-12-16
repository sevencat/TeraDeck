namespace DbDeck.Core.Services;

/// <summary>
/// 结果集分页页大小规则（对应 dbx <c>lib/dataGrid/paginationPageSize.ts</c>）：
/// 可选页大小 [50, 100, 500, 1000]，默认 100，允许自定义 1..1_000_000。
/// </summary>
public static class ResultPagination
{
    public const int DefaultPageSize = 100;

    public const int MinPageSize = 1;

    public const int MaxPageSize = 1_000_000;

    /// <summary>固定可选页大小（升序）。</summary>
    public static readonly IReadOnlyList<int> PageSizeOptions = [50, 100, 500, 1000];

    /// <summary>规范化页大小：非数字/越界回退到 fallback，再夹紧到 [Min, Max]（对应 dbx <c>normalizeResultPageSize</c>）。</summary>
    public static int NormalizePageSize(int? value, int fallback = DefaultPageSize)
    {
        int fb = Math.Clamp(fallback, MinPageSize, MaxPageSize);
        if (value is null) return fb;
        int v = value.Value;
        if (v <= 0) return fb;
        return Math.Clamp(v, MinPageSize, MaxPageSize);
    }

    /// <summary>解析字符串页大小（输入框场景）；空白/非法回退 fallback。</summary>
    public static int NormalizePageSize(string? value, int fallback = DefaultPageSize)
    {
        if (string.IsNullOrWhiteSpace(value)) return NormalizePageSize((int?)null, fallback);
        return int.TryParse(value.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed)
            ? NormalizePageSize(parsed, fallback)
            : NormalizePageSize((int?)null, fallback);
    }

    /// <summary>页大小下拉菜单选项：固定选项加当前值（若不在选项中），去重升序（对应 dbx <c>resultPageSizeMenuOptions</c>）。</summary>
    public static IReadOnlyList<int> MenuOptions(int? current = null)
    {
        var set = new SortedSet<int>(PageSizeOptions);
        if (current is int c && c > 0) set.Add(Math.Clamp(c, MinPageSize, MaxPageSize));
        return set.ToList();
    }

    /// <summary>计算总页数；total 未知（负数）返回 null。空结果仍算 1 页（与 dbx <c>grid.totalPages</c> 一致）。</summary>
    public static long? TotalPages(long? totalRows, int pageSize)
    {
        if (totalRows is not long total || total < 0) return null;
        int size = NormalizePageSize(pageSize);
        return Math.Max(1, (total + size - 1) / size);
    }
}

/// <summary>一页表数据结果（数据浏览分页：行、总数、是否还有下一页）。</summary>
public sealed record TableDataPage
{
    public Models.QueryResult Result { get; init; } = new();

    public string Table { get; init; } = "";

    public int Offset { get; init; }

    public int PageSize { get; init; } = ResultPagination.DefaultPageSize;

    /// <summary>总行数；未知时为 -1。</summary>
    public long TotalRows { get; init; } = -1;

    /// <summary>是否还有下一页（limit+1 探测或依据总数判断）。</summary>
    public bool HasMore { get; init; }

    public long? TotalPages => TotalRows >= 0 ? DbDeck.Core.Services.ResultPagination.TotalPages(TotalRows, PageSize) : null;

    public int PageNumber => PageSize > 0 ? Offset / PageSize + 1 : 1;
}
