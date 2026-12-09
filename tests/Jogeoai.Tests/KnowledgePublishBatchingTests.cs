using System.Text;
using System.Text.Json;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>K2：版本发布多行写入的分批函数（纯函数）。</summary>
public sealed class KnowledgePublishBatchingTests
{
    [Fact]
    public void Limits_AreTwoHundredRowsAndTwoMebibytes()
    {
        Assert.Equal(200, KnowledgeStore.PublishBatchMaxRows);
        Assert.Equal(2L * 1024 * 1024, KnowledgeStore.PublishBatchMaxBytes);
    }

    [Fact]
    public void EmptyInput_HasNoBatches()
        => Assert.Empty(KnowledgeStore.PlanPublishBatches([]));

    [Fact]
    public void RowLimit_SplitsEveryTwoHundredRows()
    {
        var batches = KnowledgeStore.PlanPublishBatches(Enumerable.Repeat(1_000L, 450).ToArray());
        Assert.Equal([(0, 200), (200, 200), (400, 50)], batches);
        Assert.Equal([(0, 200)], KnowledgeStore.PlanPublishBatches(Enumerable.Repeat(1L, 200).ToArray()));
        Assert.Equal([(0, 200), (200, 1)], KnowledgeStore.PlanPublishBatches(Enumerable.Repeat(1L, 201).ToArray()));
    }

    [Fact]
    public void ByteLimit_SplitsBeforeExceedingBudget_AndBoundaryIsInclusive()
    {
        // 3 × 700,000 > 2 MiB：每批 2 行。
        Assert.Equal([(0, 2), (2, 2), (4, 1)], KnowledgeStore.PlanPublishBatches(Enumerable.Repeat(700_000L, 5).ToArray()));
        // 4 × 512 KiB 正好等于 2 MiB：同一批；第 5 行另起一批。
        Assert.Equal([(0, 4), (4, 1)], KnowledgeStore.PlanPublishBatches(Enumerable.Repeat(512L * 1024, 5).ToArray()));
    }

    [Fact]
    public void OversizeRow_FormsItsOwnBatch_WithoutEmptyBatches()
    {
        Assert.Equal([(0, 1)], KnowledgeStore.PlanPublishBatches([3_000_000L]));
        Assert.Equal([(0, 1), (1, 1), (2, 1)], KnowledgeStore.PlanPublishBatches([10L, 3_000_000L, 10L]));
        Assert.Equal([(0, 1), (1, 2)], KnowledgeStore.PlanPublishBatches([3_000_000L, 10L, 10L]));
        Assert.Equal([(0, 2), (2, 1), (3, 1)], KnowledgeStore.PlanPublishBatches([10L, 10L, 3_000_000L, 3_000_000L]));
    }

    [Fact]
    public void Batches_CoverAllRowsInOrderWithoutGapsOrOverlap()
    {
        var random = new Random(20261208);
        for (var round = 0; round < 200; round++)
        {
            var rows = Enumerable.Range(0, random.Next(0, 1500))
                .Select(_ => random.Next(10) == 0 ? (long)random.Next(1, 3_000_000) : random.Next(256, 60_000)).ToArray();
            var batches = KnowledgeStore.PlanPublishBatches(rows);
            var next = 0;
            foreach (var (start, count) in batches)
            {
                Assert.Equal(next, start);
                Assert.InRange(count, 1, KnowledgeStore.PublishBatchMaxRows);
                var bytes = rows.Skip(start).Take(count).Sum();
                Assert.True(count == 1 || bytes <= KnowledgeStore.PublishBatchMaxBytes, $"批次 {start}+{count} 估算 {bytes} 字节。");
                next = start + count;
            }
            Assert.Equal(rows.Length, next);
        }
    }

    [Fact]
    public void RowEstimate_IsUtf8BytesTimesTwoPlus256()
    {
        var location = JsonSerializer.Serialize(new { value = (string?)null });
        Assert.Equal((6 + 0 + Encoding.UTF8.GetByteCount(location)) * 2 + 256L, KnowledgeStore.EstimatePublishRowBytes("中文", null, location));
        Assert.Equal((3 + 7 + 2) * 2 + 256L, KnowledgeStore.EstimatePublishRowBytes("a'b", "章节\\", "{}"));
    }

    [Fact]
    public void ThousandChineseChunks_FormFiveBatches()
    {
        var rows = Enumerable.Range(0, 1000).Select(index => KnowledgeStore.EstimatePublishRowBytes(new string('知', 1200),
            $"第{index / 50 + 1}章 > 第{index % 50 + 1}节", JsonSerializer.Serialize(new { value = $"page:{index / 4 + 1};range:0-1200" })))
            .ToArray();
        Assert.Equal(5, KnowledgeStore.PlanPublishBatches(rows).Count);
    }
}
