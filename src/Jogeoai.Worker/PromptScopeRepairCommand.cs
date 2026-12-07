using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using Jogeoai.Application;
using Jogeoai.Infrastructure;

[assembly: InternalsVisibleTo("Jogeoai.Tests")]

namespace Jogeoai.Worker;

/// <summary>一次性人工复核命令。stdout 仅承载审计 JSONL，执行前的库标识与执行结果写入 stderr。</summary>
internal static class PromptScopeRepairCommand
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false
    };

    private static bool IsRepairOption(string arg) =>
        arg.StartsWith("--PromptScopeRepair", StringComparison.OrdinalIgnoreCase) || arg.StartsWith("--Repair", StringComparison.OrdinalIgnoreCase);

    internal static bool Requested(string[] args) => args.Any(IsRepairOption);

    internal static bool ValidArguments(string[] args)
    {
        var allowed = new HashSet<string>(["--PromptScopeRepair", "--RepairTenant", "--RepairSite", "--RepairFile"], StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            if (!IsRepairOption(args[i])) continue;
            var pair = args[i].Split('=', 2);
            if (!allowed.Contains(pair[0]) || !seen.Add(pair[0])) return false;
            var value = pair.Length == 2 ? pair[1] : ++i < args.Length ? args[i] : null;
            if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal)) return false;
        }
        return seen.Contains("--PromptScopeRepair");
    }

    internal static async Task<int> RunAsync(MySqlDatabase database, AppChannelOptions app, IConfiguration cli,
        bool otherMode, TextWriter output, TextWriter diagnostics, CancellationToken ct)
    {
        try
        {
            if (otherMode) throw new ArgumentException("提问范围修复不能与其他 Worker 专用模式同时使用。");
            var store = new PromptScopeRepairStore(database, app);
            switch (cli["PromptScopeRepair"])
            {
                case "audit" when cli["RepairFile"] is null:
                    await foreach (var row in store.AuditAsync(Id("RepairTenant"), Id("RepairSite"), ct))
                        await output.WriteLineAsync(JsonSerializer.Serialize(row, Json));
                    break;
                case "apply" when !string.IsNullOrWhiteSpace(cli["RepairFile"]) && cli["RepairTenant"] is null && cli["RepairSite"] is null:
                    var rows = await ReadReviewedFileAsync(cli["RepairFile"]!, ct);
                    var count = await store.ApplyAsync(rows, diagnostics, ct);
                    await diagnostics.WriteLineAsync($"已转换 {count} 条；清单中可转 {rows.Count(r => r.Classification == "可转")} 条。");
                    break;
                default: throw new ArgumentException("请使用 audit（可选 RepairTenant / RepairSite）或 apply --RepairFile=<已确认的 JSONL 文件>。");
            }
            return 0;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or JsonException or MySqlConnector.MySqlException)
        {
            // 包括连接和 SQL 失败，均不向日志回显连接串、凭据、清单正文或文件内容。
            await diagnostics.WriteLineAsync(e is ArgumentException ? e.Message : $"提问范围修复失败（{e.GetType().Name}）。");
            return 2;
        }

        Guid? Id(string key) => cli[key] is not { } value ? null : Guid.TryParse(value, out var id) && id != Guid.Empty ? id
            : throw new ArgumentException($"{key} 需要非空 UUID。");
    }

    internal static async Task<List<PromptScopeRepairRow>> ReadReviewedFileAsync(string path, CancellationToken ct)
    {
        var rows = new List<PromptScopeRepairRow>();
        var ids = new HashSet<Guid>();
        await foreach (var line in File.ReadLinesAsync(path, ct))
        {
            var row = JsonSerializer.Deserialize<PromptScopeRepairRow>(line, Json);
            if (row is null || row.ServerUuid == Guid.Empty || string.IsNullOrWhiteSpace(row.Database) ||
                row.TenantId == Guid.Empty || row.SiteId == Guid.Empty || row.PromptId == Guid.Empty || !ids.Add(row.PromptId) ||
                string.IsNullOrWhiteSpace(row.Reason) || row.ConfigVersion == 0 || row.AddedChecks < 0 ||
                row.Classification is not ("可转" or "保留" or "人工核对") ||
                row.ScopeKeys.Concat(row.AddedTargetKeys).Any(string.IsNullOrWhiteSpace))
                throw new ArgumentException($"审计清单第 {rows.Count + 1} 行无效或提问重复。");
            rows.Add(row);
        }
        return rows;
    }
}
