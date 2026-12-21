using System.Globalization;
using System.IO.Packaging;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Jogeoai.Domain;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 信源导入的 Excel（xlsx）模板生成与解析：三列「链接（必填）/ 标题 / 发布日期（YYYY-MM-DD）」，只读第一个工作表，
/// 最多 <see cref="SourceImportRules.MaxRows"/> 个数据行；日期单元格接受 Excel 日期序列值与文本。
/// </summary>
public static class SourceImportExcel
{
    /// <summary>上传文件的最大字节数（2 MiB）。</summary>
    public const int MaxFileBytes = 2 * 1024 * 1024;

    /// <summary>xlsx 的 Content-Type。</summary>
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    /// <summary>模板下载文件名。</summary>
    public const string TemplateFileName = "信源导入模板.xlsx";

    /// <summary>模板表头。</summary>
    public static readonly IReadOnlyList<string> Headers = ["链接（必填）", "标题", "发布日期（YYYY-MM-DD）"];

    /// <summary>每个 XML 部件解压后允许的最大字符数，防止压缩炸弹。</summary>
    private const long MaxCharactersInPart = 20_000_000;

    /// <summary>
    /// 扫描的物理行上限（含空行），取 Excel 的最大行数；超过视为无效文件。整张表的解压大小已由 <see cref="MaxCharactersInPart"/> 限制，
    /// 这里不能取得太小：只设置了格式的空行（例如给几千行加了边框）也会写成 row 元素，不能因此拒绝只有少量数据行的正常文件。
    /// </summary>
    private const int MaxScannedRows = 1_048_576;

    /// <summary>生成导入模板：一个工作表，表头与一行示例。</summary>
    public static byte[] CreateTemplate()
    {
        using var stream = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook))
        {
            var workbookPart = document.AddWorkbookPart();
            workbookPart.Workbook = new Workbook();
            var sheetPart = workbookPart.AddNewPart<WorksheetPart>();
            var data = new SheetData(
                TextRow(1, Headers),
                TextRow(2, ["https://www.example.com/news/1", "示例文章标题（可留空）", "2026-12-01"]));
            sheetPart.Worksheet = new Worksheet(
                new Columns(
                    new Column { Min = 1, Max = 1, Width = 60, CustomWidth = true },
                    new Column { Min = 2, Max = 2, Width = 40, CustomWidth = true },
                    new Column { Min = 3, Max = 3, Width = 24, CustomWidth = true }),
                data);
            workbookPart.Workbook.AppendChild(new Sheets(new Sheet
            {
                Id = workbookPart.GetIdOfPart(sheetPart), SheetId = 1, Name = "信源导入"
            }));
            workbookPart.Workbook.Save();
        }
        return stream.ToArray();
    }

    /// <summary>
    /// 解析上传的 xlsx：第一个工作表的 A / B / C 列为链接、标题、发布日期；首个非空行与模板表头相同时跳过；三列都为空的行跳过并计数；
    /// 只有标题或日期而链接为空的行保留（预览时标记 invalid_url）。数据行超过 200 返回 400 IMPORT_LIMIT；不是有效 xlsx 返回 400 INVALID_EXCEL。
    /// </summary>
    /// <param name="content">文件内容。</param>
    public static SourceExcelParseResult Parse(Stream content)
    {
        try
        {
            using var document = SpreadsheetDocument.Open(content, false, new OpenSettings { MaxCharactersInPart = MaxCharactersInPart });
            var workbookPart = document.WorkbookPart ?? throw InvalidExcel();
            var sheet = workbookPart.Workbook?.Sheets?.Elements<Sheet>().FirstOrDefault() ?? throw InvalidExcel();
            if (sheet.Id?.Value is not { } relationship || workbookPart.GetPartById(relationship) is not WorksheetPart sheetPart)
                throw InvalidExcel();
            var sharedStrings = workbookPart.SharedStringTablePart?.SharedStringTable?.Elements<SharedStringItem>()
                .Select(item => StringItemText(item)).ToArray() ?? [];

            var rows = new List<SourceImportRow>();
            var skipped = 0;
            var scanned = 0;
            var headerChecked = false;
            using var reader = OpenXmlReader.Create(sheetPart);
            while (reader.Read())
            {
                if (reader.ElementType != typeof(Row) || !reader.IsStartElement) continue;
                if (++scanned > MaxScannedRows) throw InvalidExcel();
                var row = (Row)reader.LoadCurrentElement()!;
                var values = new string?[3];
                var position = 0;
                foreach (var cell in row.Elements<Cell>())
                {
                    var column = ColumnIndex(cell.CellReference?.Value) ?? position;
                    position = column + 1;
                    if (column is < 0 or > 2) continue;
                    values[column] = CellText(cell, sharedStrings, column == 2);
                }
                if (values.All(string.IsNullOrWhiteSpace)) { skipped++; continue; }
                if (!headerChecked)
                {
                    headerChecked = true;
                    if (IsHeader(values)) continue;
                }
                if (rows.Count >= SourceImportRules.MaxRows)
                    throw new CollectorStoreException("IMPORT_LIMIT", $"每次最多导入 {SourceImportRules.MaxRows} 行。", 400);
                rows.Add(new SourceImportRow(values[0]?.Trim() ?? string.Empty, Blank(values[1]), Blank(values[2])));
            }
            return new SourceExcelParseResult(rows, skipped);
        }
        catch (CollectorStoreException) { throw; }
        catch (Exception exception) when (exception is OpenXmlPackageException or InvalidDataException or FileFormatException
            or InvalidOperationException or ArgumentException or IOException or System.Xml.XmlException or FormatException
            or OverflowException or NotSupportedException)
        {
            throw InvalidExcel();
        }
    }

    /// <summary>Excel 日期序列值（1900 日期系统）转 YYYY-MM-DD；不在合理范围时返回 null。</summary>
    /// <param name="serial">序列值，可带小数（时间部分忽略）。</param>
    public static string? SerialToDate(double serial)
    {
        if (double.IsNaN(serial) || serial < 1 || serial > 2_958_465) return null;
        return DateTime.FromOADate(Math.Floor(serial)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static Row TextRow(uint index, IReadOnlyList<string> values)
    {
        var row = new Row { RowIndex = index };
        for (var column = 0; column < values.Count; column++)
            row.AppendChild(new Cell
            {
                CellReference = $"{(char)('A' + column)}{index}", DataType = CellValues.InlineString,
                InlineString = new InlineString(new Text(values[column]))
            });
        return row;
    }

    private static string? CellText(Cell cell, string[] sharedStrings, bool dateColumn)
    {
        var raw = cell.CellValue?.Text;
        var type = cell.DataType?.Value;
        if (type == CellValues.SharedString)
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) && index >= 0 && index < sharedStrings.Length
                ? sharedStrings[index] : null;
        if (type == CellValues.InlineString) return cell.InlineString is { } inline ? StringItemText(inline) : null;
        if (type == CellValues.Boolean) return raw == "1" ? "TRUE" : "FALSE";
        if (type == CellValues.Date && dateColumn && DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var iso))
            return iso.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if ((type is null || type == CellValues.Number) && dateColumn
            && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial))
            return SerialToDate(serial) ?? raw;
        return raw;
    }

    /// <summary>
    /// 字符串项（共享字符串 si 或内联字符串 is）的显示文本：t 或各富文本段 r/t 拼接；不含拼音提示 rPh
    /// （InnerText 会把 rPh 的读音一起拼进来）。
    /// </summary>
    private static string StringItemText(OpenXmlCompositeElement item)
    {
        if (item.GetFirstChild<Text>() is { } text) return text.Text;
        return string.Concat(item.Elements<Run>().Select(run => run.Text?.Text));
    }

    private static bool IsHeader(string?[] values)
    {
        static string Key(string? value) => (value ?? string.Empty).Trim().Replace('(', '（').Replace(')', '）').ToLowerInvariant();
        var first = Key(values[0]);
        return first is "链接（必填）" or "链接" or "url" or "link" || first == Key(Headers[0]);
    }

    private static int? ColumnIndex(string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return null;
        var index = 0;
        var letters = 0;
        foreach (var c in reference)
        {
            if (c is >= 'A' and <= 'Z') { index = index * 26 + (c - 'A' + 1); letters++; }
            else if (c is >= 'a' and <= 'z') { index = index * 26 + (c - 'a' + 1); letters++; }
            else break;
            if (letters > 3) return int.MaxValue;
        }
        return letters == 0 ? null : index - 1;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static CollectorStoreException InvalidExcel()
        => new("INVALID_EXCEL", "无法读取该文件，请上传按模板填写的 .xlsx 文件。", 400);
}
