using System.Text.Json;
using Jogeoai.Domain;
using MySqlConnector;

namespace Jogeoai.Infrastructure;

// Accepted collector submissions are immutable. Recover evidence at read/analysis time without
// changing an observed check, its bill, or the facts visible to a previously issued snapshot.
internal sealed record CollectorSubmissionEvidence(IReadOnlyList<string> Queries, string QueryAvailability,
    IReadOnlyList<AnalysisCitationView> LinkedSources, IReadOnlyList<AppSourceWithoutUrlView> UnlinkedSources,
    AppAnswerView? App)
{
    internal IReadOnlyList<string> CompleteQueries(IReadOnlyList<string> stored)
    {
        if (stored.Count == 0) return Queries;
        var missing = Queries.Except(stored, StringComparer.Ordinal).ToArray();
        return missing.Length == 0 ? stored : [.. stored, .. missing];
    }

    internal string EffectiveAvailability(string stored) => Queries.Count > 0 ? "available"
        : stored == "unknown" ? QueryAvailability : stored;

    internal void CompleteCitations(List<AnalysisCitationView> citations)
    {
        var seen = citations.Select(item => item.Url).ToHashSet(StringComparer.Ordinal);
        var missing = LinkedSources.Where(item => seen.Add(item.Url)).ToArray();
        if (missing.Length == 0) return;
        var ordered = citations.Concat(missing).OrderBy(item => item.Position).ToArray();
        citations.Clear();
        citations.AddRange(ordered);
    }
}

internal static class CollectorEvidenceRecovery
{
    // The task-to-check FK is the authority even on older records missing the reverse task pointer.
    // More than one accepted submission matching this check is ambiguous and yields no fallback.
    internal const string AcceptedJoin = """
        LEFT JOIN collector_result_submissions recovered ON recovered.id = (
          SELECT MIN(cs.id) FROM collector_tasks ct
          JOIN collector_result_submissions cs ON cs.collector_task_id = ct.id AND cs.tenant_id = ct.tenant_id
          WHERE c.provider IN ('app_collector', 'domestic_collector', 'web_collector') AND c.status = 'succeeded'
            AND ct.check_id = c.id AND ct.tenant_id = c.tenant_id AND cs.disposition = 'accepted'
            AND (c.result_hash IS NULL OR c.result_hash = cs.payload_hash) AND cs.received_at <= COALESCE(@evidenceAsOf, UTC_TIMESTAMP(6))
          HAVING COUNT(*) = 1)
        """;

    internal static bool Supports(string provider) => provider is "app_collector" or "domestic_collector" or WebChannelDefinition.Provider;

    // The web channel (web_collector, 12-21-web-channel-monitoring) is collected by a web node through the App node protocol, so its
    // accepted submission has the App shape (sources with titles, searchState); the old desktop web path's does not.
    private static bool AppShaped(string provider) => provider is "app_collector" or WebChannelDefinition.Provider;

    internal static async Task<CollectorSubmissionEvidence?> ReadAsync(MySqlConnection connection, MySqlTransaction? transaction,
        Guid tenantId, Guid siteId, Guid checkId, DateTimeOffset? asOf, CancellationToken ct)
    {
        await using var command = new MySqlCommand($"""
            SELECT c.provider, recovered.citations, recovered.provider_metadata FROM visibility_checks c
            {AcceptedJoin}
            WHERE c.tenant_id = UUID_TO_BIN(@tenant) AND c.site_id = UUID_TO_BIN(@site)
              AND c.id = UUID_TO_BIN(@check) AND recovered.id IS NOT NULL;
            """, connection, transaction);
        command.Parameters.AddWithValue("@tenant", tenantId.ToString());
        command.Parameters.AddWithValue("@site", siteId.ToString());
        command.Parameters.AddWithValue("@check", checkId.ToString());
        command.Parameters.AddWithValue("@evidenceAsOf", asOf?.UtcDateTime);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Decode(reader.GetString(0), reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2)) : null;
    }

    internal static CollectorSubmissionEvidence Decode(string provider, string? citationsJson, string? providerMetadataJson)
    {
        List<AnalysisCitationView> links = [];
        List<AppSourceWithoutUrlView> titles = [];
        List<string> queries = [];
        var availability = "unknown";
        AppAnswerView? app = null;
        if (!Supports(provider)) return new(queries, availability, links, titles, null);
        var isApp = AppShaped(provider);
        using var data = Parse(providerMetadataJson);
        var metadata = data?.RootElement ?? default;
        // The list the intake did not count as citations (093, PRD 4.4: search results of DeepSeek and Kimi on the web).
        var excluded = Text(Get(metadata, "citationQuality"), "excludedList");
        using var sources = Parse(citationsJson);
        if (sources?.RootElement is { ValueKind: JsonValueKind.Array } items)
        {
            var position = 0;
            foreach (var item in items.EnumerateArray())
            {
                if (excluded is not null && Text(item, "list") == excluded) continue;
                var title = Text(item, "title") ?? Text(item, "Title");
                var url = item.ValueKind == JsonValueKind.String ? item.GetString() : Text(item, "url") ?? Text(item, "Url");
                var normalized = url is null ? null : AppResultRules.NormalizeCitationUrl(url);
                if (normalized is { } link)
                {
                    position++;
                    var index = Get(item, "Position");
                    links.Add(new(link.Url, link.Domain, title, !isApp && index.ValueKind == JsonValueKind.Number
                        && index.TryGetInt32(out var order) && order > 0 ? order : position));
                }
                else if (isApp && (!string.IsNullOrWhiteSpace(title) || !string.IsNullOrWhiteSpace(Text(item, "site"))))
                    titles.Add(new(title, Text(item, "site"), Text(item, "list")));
            }
        }
        // Legacy web writes did not persist searchQueries in the trusted submission payload.
        // Arbitrary web provider metadata is not a substitute for the observed search field.
        if (!isApp) return new(queries, availability, links, titles, null);
        var state = Get(metadata, "searchState");
        var terms = Get(state, "searchQueries");
        if (terms.ValueKind == JsonValueKind.Array)
            foreach (var term in terms.EnumerateArray())
                if (term.ValueKind == JsonValueKind.String && term.GetString()?.Trim() is { Length: > 0 and <= AppResultRules.MaxSearchQueryLength } query)
                    queries.Add(query);
        availability = queries.Count > 0 ? "available" : Text(state, "queryAvailability") switch
        {
            "empty" when terms.ValueKind == JsonValueKind.Array && terms.GetArrayLength() == 0 => "empty",
            "not_exposed" => "not_exposed",
            "unreadable" => "unreadable",
            _ => "unknown",
        };
        var status = AppContractNames.TryParse<AppCitationsStatus>(Text(metadata, "citationsStatus"), out var declared)
            ? declared : (links.Count + titles.Count > 0 ? AppCitationsStatus.Read : AppCitationsStatus.NotDeclared);
        app = new(null, Text(Get(metadata, "device"), "androidVersion"), Text(Get(metadata, "app"), "package"), Text(Get(metadata, "app"), "version"),
            Visible(state, "webSearch"), Visible(state, "deepThinking"), status, Text(metadata, "citationsIssue"),
            links.Count + titles.Count, links.Count, false, Text(metadata, "screenshotSha256"), 0, Get(metadata, "citationsPartial").ValueKind == JsonValueKind.True);
        return new(queries, availability, links, titles, app);
    }

    private static JsonDocument? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonDocument.Parse(json); }
        catch (JsonException) { return null; }
    }

    private static JsonElement Get(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var child) ? child : default;
    private static string? Text(JsonElement obj, string name) => Get(obj, name) is { ValueKind: JsonValueKind.String } item ? item.GetString() : null;
    private static AppVisibleState Visible(JsonElement state, string key)
        => AppContractNames.TryParse<AppVisibleState>(Text(state, key), out var value) ? value : AppVisibleState.Unknown;
}
