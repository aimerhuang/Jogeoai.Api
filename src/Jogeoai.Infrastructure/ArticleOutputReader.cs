using System.Text;
using System.Text.Json;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 宽松读取三种文章类型的模型输出：写好的文章不因为多了字段、列表里放了对象或 JSON 转义有误而作废。
/// 只有标题或正文读不出来才算格式无效；安全检查不在这里。
/// </summary>
internal static class ArticleOutputReader
{
    private static readonly string[] UrlNames = ["url", "href", "link", "网址"];

    /// <summary>读取模型返回的 JSON；读不出对象时抛 <see cref="JsonException"/>。</summary>
    /// <param name="json">从第一个左花括号到最后一个右花括号的内容。</param>
    internal static ArticleGenerationProvider.ArticleGenerationResultPayload Read(string json)
    {
        using var document = Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
        var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in root.EnumerateObject()) fields.TryAdd(property.Name, property.Value);
        return new(Text("title"), Text("summary"), Text("bodyMarkdown"), Text("seoTitle"), Text("seoDescription"), List("keywords", false),
            // Only an explicit no counts; the article itself shows whether it was written.
            !(fields.TryGetValue("answeredQuestion", out var answered) && (answered.ValueKind == JsonValueKind.False
                || answered.ValueKind == JsonValueKind.String && string.Equals(answered.GetString()?.Trim(), "false", StringComparison.OrdinalIgnoreCase))),
            null, List("uncertainties", false), Text("disclosure"), List("sources", true));

        string? Text(string name) => fields.TryGetValue(name, out var value) ? Flat(value, false) : null;

        string[] List(string name, bool urls) => !fields.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null ? []
            : [.. (value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [value]).Select(item => Flat(item, urls)).OfType<string>().Where(text => text.Length > 0)];
    }

    private static string? Flat(JsonElement value, bool url) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Object when url => value.EnumerateObject().Where(property => UrlNames.Contains(property.Name, StringComparer.OrdinalIgnoreCase)).Select(property => Flat(property.Value, false)).FirstOrDefault(),
        JsonValueKind.Object => string.Join("：", value.EnumerateObject().Select(property => Flat(property.Value, false)).Where(text => !string.IsNullOrWhiteSpace(text))),
        JsonValueKind.Array => string.Join("\n", value.EnumerateArray().Select(item => Flat(item, false)).Where(text => !string.IsNullOrWhiteSpace(text))),
        _ => value.GetRawText()
    };

    private static JsonDocument Parse(string json)
    {
        var options = new JsonDocumentOptions { AllowTrailingCommas = true };
        try { return JsonDocument.Parse(json, options); }
        catch (JsonException) { return JsonDocument.Parse(Repair(json), options); }
    }

    // Markdown inside JSON goes wrong in two ways: line breaks that are not escaped, and escapes JSON does not know, such as "\|" in a table.
    private static string Repair(string json)
    {
        var builder = new StringBuilder(json.Length + 64);
        var inside = false;
        for (var index = 0; index < json.Length; index++)
        {
            var character = json[index];
            if (!inside) { inside = character == '"'; builder.Append(character); continue; }
            switch (character)
            {
                case '"': inside = false; builder.Append(character); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': break;
                case '\t': builder.Append("\\t"); break;
                case '\\' when index + 1 < json.Length && "\"\\/bfnrtu".Contains(json[index + 1], StringComparison.Ordinal): builder.Append(character).Append(json[++index]); break;
                case '\\': builder.Append("\\\\"); break;
                default: builder.Append(character); break;
            }
        }
        return builder.ToString();
    }
}
