using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>信源导入纯规则与 Excel：行数上限、链接 / 标题 / 日期校验、本批去重、请求摘要、回溯窗口、模板往返与日期序列值。</summary>
public sealed class SourceImportRulesTests
{
    private static readonly DateOnly Today = new(2026, 12, 18);

    [Theory]
    [InlineData(0)]
    [InlineData(201)]
    public void RowCountOutsideOneToTwoHundredIsImportLimit(int count)
    {
        var rows = Enumerable.Range(0, count).Select(index => new SourceImportRow($"https://a.test/{index}")).ToArray();
        var error = Assert.Throws<CollectorStoreException>(() => SourceImportRules.Validate(rows, Today));
        Assert.Equal(("IMPORT_LIMIT", 400), (error.Code, error.StatusCode));
        Assert.Equal("IMPORT_LIMIT", Assert.Throws<CollectorStoreException>(() => SourceImportRules.Validate(null, Today)).Code);
    }

    [Fact]
    public void TwoHundredRowsAreAccepted()
        => Assert.Equal(200, SourceImportRules.Validate(
            Enumerable.Range(0, 200).Select(index => new SourceImportRow($"https://a.test/{index}")).ToArray(), Today).Count);

    [Fact]
    public void RowsAreValidatedNormalizedAndDeduplicated()
    {
        var longTitle = new string('标', 201);
        var rows = new[]
        {
            new SourceImportRow(" https://www.Zhihu.com/p/1?utm_source=x#top ", "  知乎  ", "2026-12-01"),
            new SourceImportRow("ftp://a.test/x", "无效", "2026-12-01"),
            new SourceImportRow("https://zhihu.com/p/1", null, null),
            new SourceImportRow("https://b.test/2", null, "2026/12/2"),
            new SourceImportRow("https://c.test/3", null, "2026-13-01"),
            new SourceImportRow("https://d.test/4", null, "2026-12-19"),
            new SourceImportRow("https://e.test/5", longTitle, " "),
            new SourceImportRow("", "只有标题", "2026-12-01"),
            new SourceImportRow("https://c.test/3", null, null)
        };
        var result = SourceImportRules.Validate(rows, Today);
        var (normalized, hash) = ContentStore.OwnedUrlKey("https://zhihu.com/p/1");
        Assert.Equal((SourceImportRowStatus.Ok, normalized, hash, "知乎", (DateOnly?)new DateOnly(2026, 12, 1), "2026-12-01"),
            (result[0].Status, result[0].UrlNormalized, result[0].UrlHash, result[0].Title, result[0].PublishedDate, result[0].PublishedDateText));
        Assert.Equal("https://www.Zhihu.com/p/1?utm_source=x#top", result[0].UrlOriginal);
        Assert.Equal(SourceImportRowStatus.InvalidUrl, result[1].Status);
        Assert.Equal((SourceImportRowStatus.DuplicateInBatch, "与第 1 行链接重复。"), (result[2].Status, result[2].Message));
        Assert.Equal((SourceImportRowStatus.Ok, "2026-12-02"), (result[3].Status, result[3].PublishedDateText));
        Assert.Equal((SourceImportRowStatus.InvalidDate, "2026-13-01"), (result[4].Status, result[4].PublishedDateText));
        Assert.Equal((SourceImportRowStatus.InvalidDate, "发布日期不能晚于今天。"), (result[5].Status, result[5].Message));
        Assert.Equal((SourceImportRowStatus.Ok, 200, (DateOnly?)null), (result[6].Status, result[6].Title!.Length, result[6].PublishedDate));
        Assert.Contains("截断", result[6].Message);
        Assert.Equal(SourceImportRowStatus.InvalidUrl, result[7].Status);
        // Row 4 had an invalid date, so the later valid row with the same URL is the first valid occurrence.
        Assert.Equal(SourceImportRowStatus.Ok, result[8].Status);
        Assert.Equal(Enumerable.Range(0, rows.Length), result.Select(item => item.Index));
    }

    [Fact]
    public void RequestHashDependsOnSiteAndNormalizedInputsOnly()
    {
        var site = Guid.NewGuid();
        var a = SourceImportRules.Validate([new SourceImportRow(" https://a.test/1 ", " 标题 ", "2026/12/1")], Today);
        var b = SourceImportRules.Validate([new SourceImportRow("https://a.test/1", "标题", "2026-12-01")], Today);
        var c = SourceImportRules.Validate([new SourceImportRow("https://a.test/1", "标题", "2026-12-02")], Today);
        Assert.Equal(SourceImportRules.RequestHash(site, a), SourceImportRules.RequestHash(site, b));
        Assert.NotEqual(SourceImportRules.RequestHash(site, b), SourceImportRules.RequestHash(site, c));
        Assert.NotEqual(SourceImportRules.RequestHash(site, b), SourceImportRules.RequestHash(Guid.NewGuid(), b));
        Assert.Matches("^[0-9a-f]{64}$", SourceImportRules.RequestHash(site, a));
    }

    [Fact]
    public void PublishedDateIsSiteLocalMidnightAndBackfillIsCappedAtThirtyDays()
    {
        var shanghai = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 16, 0, 0, TimeSpan.Zero),
            SourceImportRules.PublishedAtUtc(new DateOnly(2026, 12, 1), shanghai));
        var now = new DateTimeOffset(2026, 12, 18, 6, 0, 0, TimeSpan.Zero);
        Assert.Equal(now, SourceImportRules.MonitorFrom(null, now));
        Assert.Equal(now.AddDays(-15), SourceImportRules.MonitorFrom(now.AddDays(-15), now));
        Assert.Equal(now.AddDays(-30), SourceImportRules.MonitorFrom(now.AddDays(-90), now));
        Assert.Equal(now, SourceImportRules.MonitorFrom(now.AddHours(5), now));
    }

    [Fact]
    public void PublishedDateOnAMidnightDaylightSavingGapUsesTheFirstValidLocalTime()
    {
        // Havana starts DST at 00:00 (2024-03-10 00:00 does not exist; clocks jump to 01:00 CDT = UTC-4).
        var havana = TimeZoneInfo.FindSystemTimeZoneById("America/Havana");
        var local = new DateTime(2024, 3, 10, 0, 0, 0, DateTimeKind.Unspecified);
        Assert.True(havana.IsInvalidTime(local));
        Assert.Equal(new DateTimeOffset(2024, 3, 10, 5, 0, 0, TimeSpan.Zero),
            SourceImportRules.PublishedAtUtc(new DateOnly(2024, 3, 10), havana));
        Assert.Equal(new DateTimeOffset(2024, 3, 10, 5, 0, 0, TimeSpan.Zero),
            SourceListRules.LocalDayStartUtc(havana, new DateTimeOffset(2024, 3, 10, 12, 0, 0, TimeSpan.Zero), 1));
    }

    [Fact]
    public void TemplateRoundTripsThroughTheParserAsTheExampleRow()
    {
        var template = SourceImportExcel.CreateTemplate();
        var parsed = SourceImportExcel.Parse(new MemoryStream(template));
        var row = Assert.Single(parsed.Rows);
        Assert.Equal(new SourceImportRow("https://www.example.com/news/1", "示例文章标题（可留空）", "2026-12-01"), row);
        Assert.Equal(0, parsed.SkippedEmptyRows);
        using var document = SpreadsheetDocument.Open(new MemoryStream(template), false);
        var sheet = document.WorkbookPart!.Workbook!.Sheets!.Elements<Sheet>().Single();
        Assert.Equal("信源导入", sheet.Name!.Value);
    }

    [Fact]
    public void ParserReadsSharedStringsSerialDatesTextDatesAndSkipsEmptyRows()
    {
        var bytes = Workbook(includeHeader: true,
        [
            [Shared("https://a.test/1"), Shared("标题一"), Number("46357")],          // 2026-12-01 as an Excel serial
            [Inline("https://a.test/2"), null, Inline("2026/12/2")],
            [null, null, null],
            [null, Inline("只有标题"), null],
            [Inline("https://a.test/3"), Number("123"), Number("46357.75")]
        ]);
        var parsed = SourceImportExcel.Parse(new MemoryStream(bytes));
        Assert.Equal(
        [
            new SourceImportRow("https://a.test/1", "标题一", "2026-12-01"),
            new SourceImportRow("https://a.test/2", null, "2026/12/2"),
            new SourceImportRow("", "只有标题", null),
            new SourceImportRow("https://a.test/3", "123", "2026-12-01")
        ], parsed.Rows);
        Assert.Equal(1, parsed.SkippedEmptyRows);
        // Without the template header the first row is data.
        Assert.Equal(2, SourceImportExcel.Parse(new MemoryStream(Workbook(includeHeader: false,
            [[Inline("https://a.test/1"), null, null], [Inline("https://a.test/2"), null, null]]))).Rows.Count);
    }

    [Fact]
    public void RichTextSharedStringsJoinRunsWithoutPhoneticHints()
    {
        var parsed = SourceImportExcel.Parse(new MemoryStream(Workbook(includeHeader: false,
            [[Inline("https://a.test/1"), Rich("富文本|标题"), null]])));
        Assert.Equal(new SourceImportRow("https://a.test/1", "富文本标题", null), Assert.Single(parsed.Rows));
    }

    [Fact]
    public void ThousandsOfFormattedEmptyRowsDoNotRejectASmallSheet()
    {
        var rows = new List<CellSpec?[]> { new CellSpec?[] { Inline("https://a.test/1"), null, null } };
        rows.AddRange(Enumerable.Range(0, 6000).Select(_ => new CellSpec?[] { null, null, null }));
        var parsed = SourceImportExcel.Parse(new MemoryStream(Workbook(includeHeader: true, rows)));
        Assert.Equal(new SourceImportRow("https://a.test/1"), Assert.Single(parsed.Rows));
        Assert.Equal(6000, parsed.SkippedEmptyRows);
    }

    [Fact]
    public void SerialDatesConvertWithTheNineteenHundredSystem()
    {
        Assert.Equal("2026-12-01", SourceImportExcel.SerialToDate(46357));
        Assert.Equal("1900-03-01", SourceImportExcel.SerialToDate(61));
        Assert.Null(SourceImportExcel.SerialToDate(0));
        Assert.Null(SourceImportExcel.SerialToDate(double.NaN));
    }

    [Fact]
    public void MoreThanTwoHundredDataRowsIsImportLimitAndTwoHundredIsAccepted()
    {
        var rows = (int count) => Enumerable.Range(0, count)
            .Select(index => (CellSpec?[])[Inline($"https://a.test/{index}"), null, null]).ToArray();
        Assert.Equal(200, SourceImportExcel.Parse(new MemoryStream(Workbook(true, rows(200)))).Rows.Count);
        var error = Assert.Throws<CollectorStoreException>(() => SourceImportExcel.Parse(new MemoryStream(Workbook(true, rows(201)))));
        Assert.Equal(("IMPORT_LIMIT", 400), (error.Code, error.StatusCode));
    }

    [Fact]
    public void NonXlsxContentIsInvalidExcel()
    {
        foreach (var content in new[] { "not a spreadsheet"u8.ToArray(), Array.Empty<byte>(), new byte[] { 0x50, 0x4b, 0x03, 0x04, 1, 2, 3 } })
        {
            var error = Assert.Throws<CollectorStoreException>(() => SourceImportExcel.Parse(new MemoryStream(content)));
            Assert.Equal(("INVALID_EXCEL", 400), (error.Code, error.StatusCode));
        }
    }

    private sealed record CellSpec(string Kind, string Value);
    private static CellSpec Shared(string value) => new("shared", value);
    private static CellSpec Inline(string value) => new("inline", value);
    private static CellSpec Rich(string value) => new("rich", value);
    private static CellSpec Number(string value) => new("number", value);

    /// <summary>按行生成工作簿：共享字符串、内联字符串与数字单元格；空单元格不写（不带 CellReference 的列按 r 属性定位）。</summary>
    private static byte[] Workbook(bool includeHeader, IReadOnlyList<CellSpec?[]> rows)
    {
        using var stream = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook))
        {
            var workbook = document.AddWorkbookPart();
            workbook.Workbook = new Workbook();
            var strings = workbook.AddNewPart<SharedStringTablePart>();
            strings.SharedStringTable = new SharedStringTable();
            var sheetPart = workbook.AddNewPart<WorksheetPart>();
            var data = new SheetData();
            uint rowIndex = 0;
            if (includeHeader)
                data.AppendChild(BuildRow(++rowIndex, SourceImportExcel.Headers.Select(header => (CellSpec?)Inline(header)).ToArray(), strings));
            foreach (var row in rows) data.AppendChild(BuildRow(++rowIndex, row, strings));
            sheetPart.Worksheet = new Worksheet(data);
            workbook.Workbook.AppendChild(new Sheets(new Sheet { Id = workbook.GetIdOfPart(sheetPart), SheetId = 1, Name = "Sheet1" }));
            workbook.Workbook.Save();
        }
        return stream.ToArray();
    }

    private static Row BuildRow(uint index, CellSpec?[] cells, SharedStringTablePart strings)
    {
        var row = new Row { RowIndex = index };
        for (var column = 0; column < cells.Length; column++)
        {
            if (cells[column] is not { } spec) continue;
            var cell = new Cell { CellReference = $"{(char)('A' + column)}{index}" };
            switch (spec.Kind)
            {
                case "shared":
                    strings.SharedStringTable!.AppendChild(new SharedStringItem(new Text(spec.Value)));
                    cell.DataType = CellValues.SharedString;
                    cell.CellValue = new CellValue((strings.SharedStringTable.Count() - 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case "rich":
                    // Rich-text runs plus a phonetic hint (rPh) that must not leak into the value.
                    strings.SharedStringTable!.AppendChild(new SharedStringItem(
                        spec.Value.Split('|').Select(part => (OpenXmlElement)new Run(new Text(part))).Append(
                            new PhoneticRun(new Text("ドクオン")) { BaseTextStartIndex = 0U, EndingBaseIndex = 1U })));
                    cell.DataType = CellValues.SharedString;
                    cell.CellValue = new CellValue((strings.SharedStringTable.Count() - 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case "inline":
                    cell.DataType = CellValues.InlineString;
                    cell.InlineString = new InlineString(new Text(spec.Value));
                    break;
                default:
                    cell.CellValue = new CellValue(spec.Value);
                    break;
            }
            row.AppendChild(cell);
        }
        return row;
    }
}
