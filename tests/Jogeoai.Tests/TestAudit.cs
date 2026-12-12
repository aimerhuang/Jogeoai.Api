using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jogeoai.Tests;

/// <summary>测试共用的后台审计依赖：不记日志的写入器，以及只带用户标识的操作人上下文。</summary>
internal static class TestAudit
{
    /// <summary>不记日志的审计写入器（072 未迁移的测试库上照常放行）。</summary>
    public static AdminAuditWriter Writer { get; } = new(NullLogger<AdminAuditWriter>.Instance);

    /// <summary>只带用户标识的操作人上下文。</summary>
    public static AdminActor Actor(Guid userId) => new(userId, null, null);
}
