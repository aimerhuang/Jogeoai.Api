using Jogeoai.Domain;

namespace Jogeoai.Infrastructure;

// SQL equivalent of AnalyticsCollectionScope.Classify for server-side sorting and pagination.
// Only trusted query aliases are supplied by the callers.
internal static class AnalyticsChannelSql
{
    private static readonly string ApiProviders = string.Join(", ",
        AnswerProviderDefinition.All.Where(p => p != AnswerProviderDefinition.Cloro).Select(p => $"'{p.Provider}'"));

    // Older reports trust an explicit answer_present. V2 and historical reconciliation also require actual text.
    internal static string AnswerPresent(string alias, string? scope) => scope is null
        ? $"COALESCE({alias}.answer_present, {alias}.answer IS NOT NULL AND TRIM({alias}.answer) <> '')"
        : $"(COALESCE({alias}.answer_present, TRUE) AND COALESCE(REGEXP_LIKE({alias}.answer,'[^[:space:]]'), FALSE))";

    internal static string Classification(string alias) => $"""
        CASE
          WHEN {alias}.capture_mode IN ('app','api') THEN {alias}.capture_mode
          WHEN {alias}.capture_mode = 'scraped' THEN 'web'
          WHEN {alias}.provider = 'app_collector' THEN 'app'
          WHEN {alias}.provider IN ('cloro','domestic_collector','web_collector') THEN 'web'
          WHEN {alias}.provider IN ({ApiProviders}) THEN 'api'
          ELSE 'unknown'
        END
        """;
}
