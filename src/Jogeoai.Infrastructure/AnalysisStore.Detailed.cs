using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

public sealed partial class AnalysisStore
{
    // Reads the Check, the recovered collector evidence and the citation list before any detailed write (the citation
    // list used to be read after the query events were written; this transaction never writes citations, so it reads the
    // same rows), computes every row with DetailedFactRows and writes them table by table in multi-row batches.
    private async Task WriteDetailedFactsAsync(MySqlConnection connection, MySqlTransaction transaction,
        Lease lease, bool configurationMissing, CancellationToken cancellationToken)
    {
        string prompt, locale, searchJson, provider;
        await using (var check = new MySqlCommand("""
            SELECT prompt_snapshot, locale, search_queries, provider FROM visibility_checks
            WHERE tenant_id = UUID_TO_BIN(@tenant) AND site_id = UUID_TO_BIN(@site)
              AND id = UUID_TO_BIN(@check);
            """, connection, transaction))
        {
            AddIds(check, lease);
            CountWriteBack();
            await using var reader = await check.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("待分析 Check 不存在。");
            prompt = reader.GetString(0);
            locale = reader.IsDBNull(1) ? "" : reader.GetString(1);
            searchJson = reader.IsDBNull(2) ? "[]" : reader.GetString(2);
            provider = reader.IsDBNull(3) ? "" : reader.GetString(3);
        }
        CollectorSubmissionEvidence? recovered = null;
        if (CollectorEvidenceRecovery.Supports(provider))
        {
            CountWriteBack();
            recovered = await CollectorEvidenceRecovery.ReadAsync(connection, transaction, lease.TenantId, lease.SiteId,
                lease.CheckId, null, cancellationToken);
        }
        IReadOnlyList<string> queries = JsonSerializer.Deserialize<string[]>(searchJson) ?? [];
        if (recovered is not null) queries = recovered.CompleteQueries(queries);
        await using var citations = new MySqlCommand("""
            SELECT normalized_url, title, position FROM citations
            WHERE check_id = UUID_TO_BIN(@check) ORDER BY position, id;
            """, connection, transaction);
        citations.Parameters.AddWithValue("@check", lease.CheckId.ToString());
        var raw = new List<AnalysisCitationView>();
        CountWriteBack();
        await using (var reader = await citations.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                raw.Add(new(reader.GetString(0), null, reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetInt32(2)));
        recovered?.CompleteCitations(raw);
        var configuration = SubjectConfiguration.Parse(lease.SiteId, lease.ConfigVersion, lease.Snapshot);
        var rows = DetailedFactRows(queries, prompt, locale, raw, configuration, lease.UrlVersion, configurationMissing);
        await WriteDetailedRowsAsync(connection, transaction, lease, rows, cancellationToken);
    }

    internal static string DetailHash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    internal static string BoundQueryText(string value)
    {
        var builder = new StringBuilder(Math.Min(value.Length, 2048));
        var count = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (count++ == 2048) break;
            builder.Append(rune.ToString());
        }
        return builder.ToString();
    }
}
