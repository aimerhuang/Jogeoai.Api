using System.Collections.Concurrent;
using System.Diagnostics;

namespace Jogeoai.Tests;

/// <summary>
/// 统计测试代码自建父 Activity 之下 MySqlConnector 发出的 Activity。只记录 TraceId 等于本计数器父 Activity 的条目，
/// 并行执行的其他测试类不会计入。
/// 校准（MySqlConnector 2.6.2，见 <c>KnowledgeDocumentHydrationSqlTests.CounterCalibration_CountsOneCommandPerExecution</c>）：
/// 每次命令执行一个 <c>Execute</c>，提交一个 <c>Commit</c>，打开连接一个 <c>Open</c>；开始事务不发 Activity。
/// 所以带事务的路径的往返次数是 <see cref="CommandCount"/> 加 1（开始事务）。
/// </summary>
internal sealed class SqlRoundTripCounter : IDisposable
{
    /// <summary>MySqlConnector 2.x 的 ActivitySource 名称。</summary>
    public const string MySqlConnectorSourceName = "MySqlConnector";

    /// <summary>MySqlConnector 打开连接时的 Activity 名称；不算命令执行。</summary>
    public const string OpenActivityName = "Open";

    private readonly ActivityListener listener;
    private readonly Activity parent;
    private readonly ActivityTraceId traceId;
    private readonly ConcurrentQueue<Recorded> recorded = new();

    public SqlRoundTripCounter(string name)
    {
        parent = new Activity($"Jogeoai.Tests.SqlRoundTripCounter.{name}");
        parent.SetIdFormat(ActivityIdFormat.W3C);
        parent.Start();
        traceId = parent.TraceId;
        listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == MySqlConnectorSourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) => options.Parent.TraceId == traceId
                ? ActivitySamplingResult.AllDataAndRecorded
                : ActivitySamplingResult.None,
            ActivityStopped = activity =>
            {
                if (activity.TraceId != traceId) return;
                recorded.Enqueue(new Recorded(activity.OperationName, activity.DisplayName,
                    activity.GetTagItem("db.query.text") as string ?? activity.GetTagItem("db.statement") as string));
            }
        };
        ActivitySource.AddActivityListener(listener);
    }

    /// <summary>已记录的全部 MySqlConnector Activity（包括打开连接）。</summary>
    public IReadOnlyList<Recorded> All => recorded.ToArray();

    /// <summary>命令执行：除打开连接以外的 MySqlConnector Activity。</summary>
    public IReadOnlyList<Recorded> Commands => recorded.Where(item => item.OperationName != OpenActivityName).ToArray();

    /// <summary>命令执行次数。</summary>
    public int CommandCount => Commands.Count;

    /// <summary>清空已记录的条目，继续统计。</summary>
    public void Reset() => recorded.Clear();

    public void Dispose()
    {
        listener.Dispose();
        parent.Stop();
    }

    /// <summary>一条 MySqlConnector Activity。</summary>
    public sealed record Recorded(string OperationName, string DisplayName, string? Statement);
}
