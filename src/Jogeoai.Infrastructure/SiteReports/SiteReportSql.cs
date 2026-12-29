using System.Text.Json;
using MySqlConnector;

namespace Jogeoai.Infrastructure.SiteReports;

/// <summary>快照与报告共用的语句执行和内容编码。</summary>
internal static class SiteReportSql
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task<int> ExecAsync(MySqlConnection connection, MySqlTransaction? transaction, string sql, CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    {
        await using var command = Command(connection, transaction, sql, parameters);
        return await command.ExecuteNonQueryAsync(ct);
    }

    internal static async Task<List<T>> RowsAsync<T>(MySqlConnection connection, MySqlTransaction? transaction, string sql, Func<MySqlDataReader, T> map,
        CancellationToken ct, params (string Name, object? Value)[] parameters)
    {
        await using var command = Command(connection, transaction, sql, parameters);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<T>();
        while (await reader.ReadAsync(ct)) rows.Add(map(reader));
        return rows;
    }

    internal static string? Text(this MySqlDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);

    internal static DateTimeOffset? Time(this MySqlDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(column), DateTimeKind.Utc));

    internal static T? Content<T>(string? json) where T : class => json is null ? null : JsonSerializer.Deserialize<T>(json, Json);

    /// <summary>主机名：小写、punycode，保留 www。</summary>
    internal static string Host(string url) => new Uri(url).IdnHost.TrimEnd('.').ToLowerInvariant();

    private static MySqlCommand Command(MySqlConnection connection, MySqlTransaction? transaction, string sql, (string Name, object? Value)[] parameters)
    {
        var command = new MySqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value is Guid id ? id.ToString() : value ?? DBNull.Value);
        return command;
    }
}
