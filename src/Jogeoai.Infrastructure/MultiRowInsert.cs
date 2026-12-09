using System.Text;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 多行 INSERT 的分批与语句构造，供知识库版本发布（第一批 K2）和分析写回（第二批 W1）共用。
/// 值一律走参数（MySqlConnector 默认在客户端替换参数，没有占位符个数上限），不拼接文本。
/// </summary>
internal static class MultiRowInsert
{
    /// <summary>一行写入的估算字节数：各字符串值的 UTF-8 字节数之和乘 2（最坏情况下的转义）再加 256。</summary>
    internal static long EstimateRowBytes(params string?[] values)
    {
        long bytes = 0;
        foreach (var value in values)
            if (value is not null) bytes += Encoding.UTF8.GetByteCount(value);
        return bytes * 2 + 256;
    }

    /// <summary>
    /// 按原顺序把各行分成连续的批次：每批不超过 <paramref name="maxRows"/> 行，估算字节不超过 <paramref name="maxBytes"/>；
    /// 单行超过字节上限时单独成一批。空输入没有批次。
    /// </summary>
    internal static IReadOnlyList<(int Start, int Count)> PlanBatches(IReadOnlyList<long> rowBytes, int maxRows, long maxBytes)
    {
        var batches = new List<(int Start, int Count)>();
        var start = 0;
        var count = 0;
        long bytes = 0;
        for (var index = 0; index < rowBytes.Count; index++)
        {
            if (count > 0 && (count >= maxRows || bytes + rowBytes[index] > maxBytes))
            {
                batches.Add((start, count));
                start = index;
                count = 0;
                bytes = 0;
            }
            count++;
            bytes += rowBytes[index];
        }
        if (count > 0) batches.Add((start, count));
        return batches;
    }

    /// <summary>
    /// 构造 <c>INSERT INTO 表 (列…) VALUES (…), (…);</c>，共 <paramref name="rowCount"/> 行。
    /// <paramref name="values"/> 与 <paramref name="columns"/> 一一对应，是每列的值表达式：逐行参数写成 <c>@名称#</c>，
    /// 第 r 行替换为 <see cref="Parameter"/>(<c>@名称</c>, r)；不带 # 的参数整条语句共用一个。
    /// </summary>
    internal static string Sql(string table, IReadOnlyList<string> columns, IReadOnlyList<string> values, int rowCount)
    {
        if (columns.Count == 0 || columns.Count != values.Count)
            throw new ArgumentException("多行写入的列与值表达式必须一一对应。");
        if (rowCount < 1) throw new ArgumentOutOfRangeException(nameof(rowCount));
        var template = "(" + string.Join(", ", values) + ")";
        var builder = new StringBuilder(64 + table.Length + rowCount * (template.Length + 16));
        builder.Append("INSERT INTO ").Append(table).Append(" (").AppendJoin(", ", columns).Append(")\nVALUES ");
        for (var row = 0; row < rowCount; row++)
        {
            if (row > 0) builder.Append(",\n       ");
            builder.Append(template.Replace("#", RowSuffix(row), StringComparison.Ordinal));
        }
        return builder.Append(';').ToString();
    }

    /// <summary>第 <paramref name="row"/> 行（从 0 起）的参数名，例如 <c>@hash</c> 的第 12 行为 <c>@hash_12</c>。</summary>
    internal static string Parameter(string name, int row) => name + RowSuffix(row);

    private static string RowSuffix(int row) => "_" + row.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>一张表的多行写入形状：列名与每列的值表达式一一对应，逐行参数写成 <c>@名称#</c>（见 <see cref="MultiRowInsert.Sql"/>）。</summary>
internal sealed record MultiRowTable(string Table, IReadOnlyList<string> Columns, IReadOnlyList<string> Values)
{
    /// <summary>含 <paramref name="rowCount"/> 行的多行 INSERT 语句。</summary>
    internal string Sql(int rowCount) => MultiRowInsert.Sql(Table, Columns, Values, rowCount);
}
