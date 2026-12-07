using Jogeoai.Domain;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

public sealed partial class AndroidWebNodeStore
{
    /// <inheritdoc/>
    public Task<int> ExpireAsync(CancellationToken ct) => Transaction(async (c, t, token) =>
    {
        if (!await Installed(c, t, token)) return 0;
        var tasks = await QueryRowsAsync(c, t, """
            SELECT BIN_TO_UUID(q.id),BIN_TO_UUID(q.tenant_id),BIN_TO_UUID(q.check_id),q.lease_version,
              a.intent_at IS NOT NULL,q.attempt_count,q.web_queue_deadline_at<=UTC_TIMESTAMP(6),
              a.execution_deadline_at<=UTC_TIMESTAMP(6),q.status,a.send_state
            FROM collector_tasks q LEFT JOIN collector_android_web_attempts a ON a.task_id=q.id AND a.lease_version=q.lease_version
            WHERE q.channel='consumer_web' AND q.required_web_executor='android_browser' AND
              ((q.status IN ('pending','retryable_failed') AND q.web_queue_deadline_at<=UTC_TIMESTAMP(6)) OR
               (q.status IN ('leased','collecting') AND (a.execution_deadline_at<=UTC_TIMESTAMP(6) OR
                 (q.lease_until<=UTC_TIMESTAMP(6) AND a.intent_at IS NULL))))
            ORDER BY q.run_id,q.id LIMIT 50 FOR UPDATE SKIP LOCKED;
            """, token);
        foreach (var r in tasks)
        {
            var id = Guid.Parse(r[0]);
            bool queued = r[8] is "pending" or "retryable_failed";
            if (!queued)
                await ExecuteAsync(c, t, """
                    UPDATE collector_android_web_attempts SET ended_at=UTC_TIMESTAMP(6),failure_phase=COALESCE(failure_phase,IF(intent_at IS NULL,'open','read')),
                      failure_code=COALESCE(failure_code,'lease_expired'),send_state=IF(send_state='intent','unknown',send_state)
                    WHERE task_id=UUID_TO_BIN(@id) AND lease_version=@v AND ended_at IS NULL;
                    """, token, ("@id", r[0]), ("@v", int.Parse(r[3])));
            // An unreported, intent-free expiry consumes one attempt. Uncertain sends can never be requeued.
            if (!queued && !Flag(r[4]) && int.Parse(r[5]) < 3 && !Flag(r[6]) && !Flag(r[7]))
                await Requeue(c, t, id, false, token);
            else
            {
                var code = queued && int.Parse(r[3]) == 0 ? "WEB_ANDROID_NOT_STARTED"
                    : Flag(r[4]) && r[9] != "sent" ? "WEB_ANDROID_SEND_UNKNOWN" : "WEB_ANDROID_FAILED";
                await Terminal(c, t, id, Guid.Parse(r[1]), Guid.Parse(r[2]), code, token);
            }
        }
        return tasks.Count;
    }, ct);
}
