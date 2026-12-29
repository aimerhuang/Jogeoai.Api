using System.Diagnostics.CodeAnalysis;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>体检测试共用的数据与报告邮件替身。</summary>
internal static class FreeCheckFakes
{
    /// <summary>一个不会与其他用例重复的收件邮箱：同一邮箱每天只能提交一份。</summary>
    internal static FreeCheckContact Contact(bool consent = false) => new($"check-{Guid.NewGuid():N}@example.test", consent);

    /// <summary>运行 App 截止处理，直到这个 Run 没有未结束的任务。处理一次最多结束一千条、先到期的在前，其他用例留在库里的过期任务可能排在前面。</summary>
    internal static async Task ExpireAsync(AppLeaseSqlTests.Pool pool, Guid run)
    {
        for (var pass = 0; pass < 100 && await pool.CountAsync("""
            SELECT COUNT(*) FROM collector_tasks WHERE run_id = UUID_TO_BIN(@run) AND deadline_at <= UTC_TIMESTAMP(6) AND status NOT IN ('succeeded', 'terminal_failed');
            """, ("@run", run.ToString())) > 0; pass++) await new AppCollectionStore(pool.Database).ExpireOverdueTasksAsync();
    }

    /// <summary>记录发送内容、可以按顺序失败的发送器。</summary>
    internal sealed class Mail : IFreeCheckEmailSender
    {
        /// <summary>一封被接受的邮件；Kind 为 report 或 no_answer。</summary>
        internal sealed record Message(string Kind, string Email, string Url, DateTimeOffset ExpiresAt, byte[]? Pdf);

        /// <summary>已接受的邮件，按发送顺序。</summary>
        internal List<Message> Sent { get; } = [];

        /// <summary>接下来几次发送依次抛出的异常；取空后正常发送。</summary>
        internal Queue<Exception> Failures { get; } = [];

        /// <summary>发送次数，含失败的。</summary>
        internal int Attempts { get; private set; }

        /// <inheritdoc />
        public bool IsConfigured { get; set; } = true;

        /// <inheritdoc />
        public bool TryBuildReportUrl(string token, [NotNullWhen(true)] out string? url)
        {
            url = IsConfigured ? $"https://site.example.test/check/{token}" : null;
            return url is not null;
        }

        /// <inheritdoc />
        public Task SendReportAsync(string email, string reportUrl, DateTimeOffset expiresAt, byte[]? pdf, CancellationToken cancellationToken = default)
            => SendAsync(new("report", email, reportUrl, expiresAt, pdf));

        /// <inheritdoc />
        public Task SendNoAnswerAsync(string email, string reportUrl, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
            => SendAsync(new("no_answer", email, reportUrl, expiresAt, null));

        private Task SendAsync(Message message)
        {
            // Several mails are sent at the same time.
            lock (Sent)
            {
                Attempts++;
                if (Failures.TryDequeue(out var failure)) return Task.FromException(failure);
                Sent.Add(message);
                return Task.CompletedTask;
            }
        }
    }
}
