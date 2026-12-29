using System.Globalization;
using System.Text;

namespace Jogeoai.Domain;

/// <summary>免费体检使用的名称规范化与固定提问模板。</summary>
public static class FreeCheckRules
{
    /// <summary>规范化三项访客输入，校验失败时报告对应的表单字段。</summary>
    public static FreeCheckInput Normalize(string? brand, string? category, string? competitor)
    {
        var brandName = NormalizeField(brand, "brandName");
        var categoryName = NormalizeField(category, "category");
        var competitorName = NormalizeField(competitor, "competitorName");
        if (string.Equals(brandName, competitorName, StringComparison.OrdinalIgnoreCase))
            throw new FreeCheckInputException("competitorName", "竞品名称须与品牌名称不同。");
        return new(brandName, categoryName, competitorName);
    }

    /// <summary>按模板顺序生成两个品类提问和一个对比提问，逐条通过 App 渠道检查。</summary>
    public static IReadOnlyList<string> Prompts(FreeCheckInput input)
    {
        string[] prompts = [$"{input.Category}有哪些值得推荐的品牌？", $"想买{input.Category}，哪个牌子口碑好、值得选？",
            $"{input.BrandName}和{input.CompetitorName}相比怎么样，哪个更值得选？"];
        for (var index = 0; index < prompts.Length; index++)
            if (!AppPromptRules.Evaluate(prompts[index]).Accepted)
                throw new FreeCheckInputException(index < 2 ? "category" : "brandName", "当前输入无法生成 AI 平台可以采集的提问。");
        return prompts;
    }

    /// <summary>
    /// 判断一份仍在生成的体检是否已经停滞：每条未结束的检测都至少被尝试过一次、当前没有设备在采集它，
    /// 并且整份体检的全部任务已经连续 <paramref name="stallMinutes"/> 分钟没有任何变化。
    /// 同一台设备隔 5 分钟（<see cref="AppPoolRules.SameTaskRetrySeconds"/>）就能重领同一条任务，失败后这么久都没有设备再领，
    /// 说明能试的设备已经离线、暂停或做不了，继续等待多半不会带来新的回答。阈值因此应大于 5 分钟。
    /// </summary>
    /// <param name="open">尚未结束（pending / running）的检测对应的采集任务状态。</param>
    /// <param name="idleSeconds">距整份体检任意一条任务最近一次变化的秒数。</param>
    /// <param name="stallMinutes">停滞阈值（分钟），不大于 0 时恒为未停滞。</param>
    public static bool Stalled(IReadOnlyCollection<FreeCheckOpenTask> open, long idleSeconds, int stallMinutes) =>
        stallMinutes > 0 && open.Count > 0 && idleSeconds >= stallMinutes * 60L
        && open.All(task => task.AttemptCount >= 1 && !task.InFlight);

    private static string NormalizeField(string? value, string field)
    {
        string normalized;
        try { normalized = (value ?? "").Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { throw new FreeCheckInputException(field, "输入含有无法识别的字符。"); }
        if (normalized.Contains("://", StringComparison.Ordinal) || normalized.Contains("www.", StringComparison.OrdinalIgnoreCase))
            throw new FreeCheckInputException(field, "名称中不能包含网址。");

        var result = new StringBuilder();
        var pendingSpace = false;
        var count = 0;
        foreach (var rune in normalized.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.SpaceSeparator)
            {
                pendingSpace = result.Length > 0;
                continue;
            }
            if (!Rune.IsLetter(rune) && !Rune.IsNumber(rune) && rune.Value is not ('·' or '-' or '&' or '+' or '.' or '\''))
                throw new FreeCheckInputException(field, "只允许文字、数字、空格和连接符号 · - & + . '。");
            if (pendingSpace)
            {
                result.Append(' ');
                count++;
                pendingSpace = false;
            }
            result.Append(rune.ToString());
            if (++count > 30) throw new FreeCheckInputException(field, "请输入 1 至 30 个字符。");
        }
        if (count == 0) throw new FreeCheckInputException(field, "请输入 1 至 30 个字符。");
        return result.ToString();
    }
}
