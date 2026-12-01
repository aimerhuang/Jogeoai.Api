using Jogeoai.Domain;
using MySqlConnector;
using static Jogeoai.Infrastructure.DomesticCollectorStore;

namespace Jogeoai.Infrastructure;

public sealed partial class AppCollectorPoolStore
{
    /// <inheritdoc />
    public Task<string> ReportSentAsync(AppSentCommand command, CancellationToken cancellationToken = default)
        => InTransactionAsync(async (c, t, ct) =>
        {
            await AppChannelSchema.RequireEnrollmentAsync(c, t, ct);
            // The accepted receipt updates the node's clock measurement. Take its lock before any binding lock,
            // matching the report path even when the send belongs to a different device of the same node.
            await LockNodeAsync(c, t, command.NodeId, ct);
            var binding = await LockBindingAsync(c, t, command.NodeId, command.BindingId, wholeDevice: false, ct);
            if (binding is null) return Reject<string>(await ForbidBindingAsync(c, t, command.NodeId, command.BindingId, "sent", ct));
            var live = await QuerySingleAsync(c, t, """
                SELECT 1 FROM collector_tasks WHERE id = UUID_TO_BIN(@task) AND lease_version = @version
                AND lease_owner = @node AND lease_app_binding_id = UUID_TO_BIN(@binding) AND status IN ('leased','collecting')
                AND lease_until > UTC_TIMESTAMP(6) FOR UPDATE;
                """, ct, ("@task", command.TaskId.ToString()), ("@version", command.LeaseVersion), ("@node", command.NodeId),
                ("@binding", command.BindingId.ToString()));
            var send = await RecordSendAsync(c, t, command, live is not null, ct);
            if (send.Disposition == "accepted")
                await ExecuteAsync(c, t, """
                    UPDATE collector_app_nodes SET clock_skew_ms = TIMESTAMPDIFF(MICROSECOND, @reported, @received) DIV 1000,
                        clock_skew_at = @received WHERE node_id = @node;
                    """, ct, ("@reported", command.SentAt.UtcDateTime), ("@received", send.ReceivedAt.UtcDateTime), ("@node", command.NodeId));
            if (send.Disposition == "stale")
                await InsertEventAsync(c, t, new AppEvent("sent_stale", NodeActor(command.NodeId), command.NodeId, binding.Id,
                    binding.PlatformCode, command.TaskId, new { command.LeaseVersion }), ct);
            return Done(send.Disposition);
        }, cancellationToken);

    private sealed record SendReceipt(string Disposition, DateTimeOffset ReceivedAt = default, DateTimeOffset LeasedAt = default,
        DateTimeOffset? PreviouslySentAt = null);

    // The caller has locked the binding and task; all device leases lock every binding of the device.
    private static async Task<SendReceipt> RecordSendAsync(MySqlConnection c, MySqlTransaction t, AppSentCommand command, bool live, CancellationToken ct)
    {
        object[] args = [("@task", command.TaskId.ToString()), ("@version", command.LeaseVersion), ("@node", command.NodeId),
            ("@binding", command.BindingId.ToString()), ("@sent", command.SentAt.UtcDateTime)];
        const string owner = "task_id = UUID_TO_BIN(@task) AND lease_version = @version AND binding_id = UUID_TO_BIN(@binding) AND node_id = @node";
        var row = await QuerySingleAsync(c, t, $"""
            SELECT DATE_FORMAT(sent_at, '%Y-%m-%dT%H:%i:%s.%fZ'), COALESCE(reported_sent_at, sent_at) = @sent, send_state,
                   DATE_FORMAT(UTC_TIMESTAMP(6), '%Y-%m-%dT%H:%i:%s.%fZ'), DATE_FORMAT(leased_at, '%Y-%m-%dT%H:%i:%s.%fZ')
            FROM collector_app_device_attempts WHERE {owner} FOR UPDATE;
            """, ct, args);
        if (row is null) return new("stale");
        var received = ParseIso(row[3]);
        var leased = ParseIso(row[4]);
        if (Flag(row[1])) return new("duplicate", received, leased, ParseIso(row[0]));
        if (row[2] == "not_sent" || row[0].Length > 0)
            throw new CollectorStoreException("INVALID_SENT_AT", "发送报告与已有回执冲突，请人工核对。", 409);
        if (!live) return new("stale");
        await ExecuteAsync(c, t, $"""
            UPDATE collector_app_device_attempts SET sent_at = @received, reported_sent_at = @sent, send_state = 'sent' WHERE {owner};
            """, ct, [..args, ("@received", received.UtcDateTime)]);
        return new("accepted", received, leased);
    }
}
