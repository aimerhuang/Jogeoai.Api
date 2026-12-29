using System.Diagnostics;
using Jogeoai.Application;
using Jogeoai.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 生成体检解读：领取 → 并行起草「怎么说这个品牌」与「买家需求」→ 核对 → 保存。只有一部分失败时，过一会儿只重做失败的那部分；仍然失败才只用写成的部分。
/// 日志只有体检标识、模型、用时、条数与原因码，不含名称、回答、提示词或模型返回的内容。
/// </summary>
/// <param name="store">生成状态。</param>
/// <param name="research">模型网关配置的来源。</param>
/// <param name="provider">模型调用。</param>
/// <param name="options">开关与时限。</param>
/// <param name="logger">日志。</param>
/// <param name="time">时钟；省略时用系统时钟。</param>
public sealed class FreeCheckInsightService(IFreeCheckInsightStore store, IResearchStore research, IFreeCheckInsightProvider provider,
    IOptions<FreeCheckOptions> options, ILogger<FreeCheckInsightService> logger, TimeProvider? time = null) : IFreeCheckInsightService
{
    private static readonly EventId ReadyEvent = new(4408, "FreeCheckInsightReady");
    private static readonly EventId MissingEvent = new(4409, "FreeCheckInsightMissing");
    // Between the two attempts.
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(20);
    // On top of the time limit: the pause before the second attempt, checking and saving, and a slow database.
    private static readonly TimeSpan LeaseReserve = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan[] WriteRetryDelays = [TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];
    private readonly TimeProvider clock = time ?? TimeProvider.System;

    /// <inheritdoc />
    public async Task<bool> EnsureAsync(Guid checkId, FreeCheckResult result, CancellationToken ct)
    {
        var limit = TimeSpan.FromSeconds(options.Value.InsightTimeoutSeconds);
        var (claim, ticket) = await store.TryBeginAsync(checkId, limit + LeaseReserve, ct);
        if (ticket is null) return claim == FreeCheckInsightClaim.Settled;
        var paused = false;
        try
        {
            if (!options.Value.InsightEnabled) return await GiveUpAsync(ticket, "DISABLED");
            var record = FreeCheckInsightRules.Record(result);
            if (record.Answers.Count < FreeCheckInsightRules.MinAnswers) return await GiveUpAsync(ticket, "TOO_FEW_ANSWERS");
            if (await ConfigurationAsync(ct) is not { } configuration) return await GiveUpAsync(ticket, "MODEL_NOT_CONFIGURED");

            // One answer to an open question makes no table, so there is nothing to ask for.
            var comparable = record.OpenAnswers.Count >= FreeCheckInsightRules.MinAnswers;
            Outcome<FreeCheckPortraitDraft>? portrait = null;
            var needs = comparable ? null : new Outcome<IReadOnlyList<FreeCheckNeedDraft>>(null, null, null);
            while (true)
            {
                var started = Stopwatch.StartNew();
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(limit);
                // What is there already has been paid for, and what was refused will be refused again: only the rest is asked for.
                var first = portrait is not null && !MayPass(portrait.Code) ? Task.FromResult(portrait) : AttemptAsync(() => provider.PortrayAsync(record, configuration, budget.Token), ct);
                var second = needs is not null && !MayPass(needs.Code) ? Task.FromResult(needs) : AttemptAsync(() => provider.ListNeedsAsync(record, configuration, budget.Token), ct);
                await Task.WhenAll(first, second);
                ct.ThrowIfCancellationRequested();
                (portrait, needs) = (first.Result, second.Result);

                var verdict = FreeCheckInsightRules.Check(record, portrait.Draft, needs.Draft);
                var dropped = Describe(verdict.Dropped);
                var failed = portrait.Code ?? needs.Code;
                var empty = failed is null && verdict.Insight is null;
                var again = ticket.Attempt < FreeCheckInsightRules.MaxAttempts && (empty || MayPass(portrait.Code) || MayPass(needs.Code));
                if (verdict.Insight is { } insight && !again)
                {
                    // The answers were paid for with a model call: the result is written even when the process is asked to stop now.
                    if (!await WriteAsync(() => store.SaveAsync(ticket, insight, provider.ModelVersion, provider.PromptVersion, CancellationToken.None))) return Replaced(ticket);
                    logger.LogInformation(ReadyEvent, "FreeCheckInsightReady check={CheckId} attempt={Attempt} model={Model} prompt={Prompt} kept={Kept} dropped={Dropped} portrait={Portrait} needs={Needs} elapsedMs={ElapsedMs}",
                        checkId, ticket.Attempt, provider.ModelVersion, provider.PromptVersion, verdict.Kept, dropped, portrait.Code ?? "ok",
                        comparable ? needs.Code ?? "ok" : "skipped", started.ElapsedMilliseconds);
                    return true;
                }

                var reason = failed ?? "NOTHING_LEFT";
                logger.LogWarning(MissingEvent, "FreeCheckInsightMissing check={CheckId} attempt={Attempt} code={Code} error={ErrorType} dropped={Dropped} final={Final} elapsedMs={ElapsedMs}",
                    checkId, ticket.Attempt, reason, (portrait.Error ?? needs.Error)?.GetType().Name, dropped, !again, started.ElapsedMilliseconds);
                if (!again) return await WriteAsync(() => store.GiveUpAsync(ticket, reason, CancellationToken.None)) || Replaced(ticket);
                // Both parts were there and nothing of them could be used: both are asked for again.
                if (empty) (portrait, needs) = (null, comparable ? null : needs);
                paused = true;
                await Task.Delay(RetryDelay, clock, ct);
                if (await WriteAsync(() => store.TryRenewAsync(ticket, limit + LeaseReserve, ct)) is not { } renewed) return Replaced(ticket);
                (ticket, paused) = (renewed, false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A shutdown is nobody's failure: the next process starts over without having used up an attempt, unless this one had already failed.
            await WriteAsync(() => store.ReleaseAsync(ticket, TimeSpan.Zero, countAttempt: paused, CancellationToken.None));
            throw;
        }
        catch (Exception)
        {
            // Not the model, whose failures end above: given back, so that the next try does not have to wait for the end of the lease.
            await WriteAsync(() => store.ReleaseAsync(ticket, RetryDelay, countAttempt: true, CancellationToken.None));
            throw;
        }
    }

    // A wrong key or a refused request will not get better in half a minute.
    private static bool MayPass(string? code) => code is not (null or "MODEL_CONFIG_INVALID" or "MODEL_REJECTED");

    private async Task<bool> GiveUpAsync(FreeCheckInsightTicket ticket, string reason)
    {
        logger.LogInformation(MissingEvent, "FreeCheckInsightMissing check={CheckId} attempt={Attempt} code={Code} final={Final}", ticket.CheckId, ticket.Attempt, reason, true);
        return await WriteAsync(() => store.GiveUpAsync(ticket, reason, CancellationToken.None)) || Replaced(ticket);
    }

    // Held up for longer than the lease: another instance writes the interpretation, and the mail has to wait for that one.
    private bool Replaced(FreeCheckInsightTicket ticket)
    {
        logger.LogWarning(MissingEvent, "FreeCheckInsightMissing check={CheckId} attempt={Attempt} code={Code} final={Final}", ticket.CheckId, ticket.Attempt, "REPLACED", false);
        return false;
    }

    // One blink of the database must not cost what the model has written.
    private async Task<T> WriteAsync<T>(Func<Task<T>> write)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await write();
            }
            catch (Exception exception) when (attempt < WriteRetryDelays.Length && exception is not OperationCanceledException)
            {
                await Task.Delay(WriteRetryDelays[attempt], clock, CancellationToken.None);
            }
        }
    }

    private async Task<ResearchProviderConfiguration?> ConfigurationAsync(CancellationToken ct)
    {
        var configuration = await research.GetProviderConfigurationAsync(FreeCheckInsightProvider.ProviderName, ct)
            ?? await research.GetProviderConfigurationAsync("openai-api", ct);
        return LunaGatewayClient.IsConfigured(configuration, FreeCheckInsightProvider.ProviderName) ? configuration : null;
    }

    private sealed record Outcome<T>(T? Draft, string? Code, Exception? Error) where T : class;

    // One call failing must not take the other one with it, so nothing is thrown except for a shutdown.
    private static async Task<Outcome<T>> AttemptAsync<T>(Func<Task<T>> call, CancellationToken ct) where T : class
    {
        try
        {
            return new(await call(), null, null);
        }
        catch (FreeCheckInsightException exception)
        {
            return new(null, exception.Code, exception.InnerException ?? exception);
        }
        catch (OperationCanceledException exception) when (!ct.IsCancellationRequested)
        {
            return new(null, "MODEL_TIMEOUT", exception);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new(null, "MODEL_FAILED", exception);
        }
    }

    private static string Describe(IReadOnlyDictionary<string, int> dropped) =>
        dropped.Count == 0 ? "none" : string.Join(',', dropped.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => $"{entry.Key}:{entry.Value}"));
}
