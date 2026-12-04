using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Jogeoai.Infrastructure;

namespace Jogeoai.Worker;

/// <summary>
/// 一次性历史盘点及补算命令；通过 Worker 主程序启动，无后台采集服务。参数只从命令行读取（见 Program.cs）。
/// audit：只读盘点；repair：按批次分段补登记并建补算 release，可中断后用同一批次键续跑；
/// status：只读查看批次；unrecoverable：输出无法恢复的回答 ID 与原因；publish：补算 release 停在等待口碑时，显式接受待判定后发布。
/// </summary>
internal static class AnalyticsHistoryCommand
{
    // 中文提示原样输出，便于运维直接阅读。
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    /// <summary>
    /// 从命令行参数中取出补算动作；没有 --AnalyticsHistory 时返回 null，普通 Worker 照常启动。
    /// 给了参数但取值为空或未知时仍进入命令，由 <see cref="RunAsync"/> 报参数错误，绝不回退为启动后台服务。
    /// </summary>
    internal static string? Action(IConfiguration commandLine) => commandLine["AnalyticsHistory"]?.Trim();

    internal static async Task RunAsync(MySqlDatabase db, IConfiguration config, string action, CancellationToken ct)
    {
        var store = new AnalyticsHistoryStore(db);
        try
        {
            var tenant = Id(config, "HistoryTenant");
            var site = Id(config, "HistorySite");
            switch (action)
            {
                case "audit":
                {
                    var (from, to) = Window(config);
                    await foreach (var row in store.AuditAsync(tenant, site, from, to, ct, SegmentSize(config)))
                        Console.WriteLine(JsonSerializer.Serialize(row, Json));
                    break;
                }
                case "repair" when tenant.HasValue && site.HasValue:
                {
                    var (from, to) = Window(config);
                    var result = await store.RepairAsync(tenant.Value, site.Value, from, to, Batch(config),
                        new AnalyticsHistoryRepairOptions(SegmentSize(config), Flag(config, "HistoryAllowSiteRebuild")), ct);
                    Console.WriteLine(JsonSerializer.Serialize(result, Json));
                    break;
                }
                case "status" when tenant.HasValue && site.HasValue:
                    Console.WriteLine(JsonSerializer.Serialize(
                        await store.StatusAsync(tenant.Value, site.Value, Batch(config), ct)
                        ?? throw new AnalyticsHistoryException("HISTORY_BATCH_NOT_FOUND", "批次不存在。"), Json));
                    break;
                case "unrecoverable" when tenant.HasValue && site.HasValue:
                    await foreach (var (checkId, reasonCode) in store.UnrecoverableAsync(tenant.Value, site.Value, Batch(config), ct))
                        Console.WriteLine(JsonSerializer.Serialize(new { checkId, reasonCode }, Json));
                    break;
                case "publish" when tenant.HasValue && site.HasValue:
                    if (!Flag(config, "HistoryAcceptPendingReputation"))
                        throw new ArgumentException("publish 会把尚待判定的口碑一起发布，需显式加 --HistoryAcceptPendingReputation=true。");
                    Console.WriteLine(JsonSerializer.Serialize(
                        await store.PublishAsync(tenant.Value, site.Value, Batch(config), true, ct), Json));
                    break;
                default:
                    throw new ArgumentException("AnalyticsHistory 支持 audit、repair、status、unrecoverable 或 publish；除 audit 外需明确指定 HistoryTenant、HistorySite 和 HistoryBatch。");
            }
        }
        catch (AnalyticsHistoryException exception)
        {
            Fail(exception.Code, exception.Message);
        }
        catch (ArgumentException exception)
        {
            Fail("HISTORY_INVALID_ARGUMENT", exception.Message);
        }
    }

    private static void Fail(string code, string message)
    {
        Console.Error.WriteLine(JsonSerializer.Serialize(new { error = new { code, message } }, Json));
        Environment.ExitCode = 2;
    }

    private static (DateTimeOffset From, DateTimeOffset To) Window(IConfiguration config)
    {
        var from = Timestamp(config["HistoryFrom"], "HistoryFrom");
        var to = Timestamp(config["HistoryTo"], "HistoryTo");
        if (from >= to) throw new ArgumentException("HistoryFrom 应早于 HistoryTo。");
        return (from, to);
    }

    private static string Batch(IConfiguration config)
        => config["HistoryBatch"] ?? throw new ArgumentException("需要 --HistoryBatch。");

    private static int SegmentSize(IConfiguration config) => config["HistorySegmentSize"] is not { } value
        ? AnalyticsHistoryStore.DefaultSegmentSize
        : int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var size) && size is >= 1 and <= 5000
            ? size
            : throw new ArgumentException("HistorySegmentSize 需为 1–5000 的整数。");

    private static Guid? Id(IConfiguration config, string key) => config[key] is not { } value ? null
        : Guid.TryParse(value, out var id) ? id : throw new ArgumentException($"{key} 需要是 UUID。");

    private static bool Flag(IConfiguration config, string key) => config[key] is not { } value ? false
        : bool.TryParse(value, out var flag) ? flag : throw new ArgumentException($"{key} 只接受 true 或 false。");

    private static DateTimeOffset Timestamp(string? value, string key)
    {
        if (value is null || !value.EndsWith('Z') && !System.Text.RegularExpressions.Regex.IsMatch(value, @"[+-]\d\d:\d\d$")
            || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var result))
            throw new ArgumentException($"{key} 需要带时区的 ISO 日期时间。");
        return result.ToUniversalTime();
    }
}
