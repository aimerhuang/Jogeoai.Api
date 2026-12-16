using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>
/// App 回答长截图存证（迁移 086）的规则：大小与尺寸上限、哈希格式、错误码与状态推导。状态不落库：
/// 回答元数据的 app.screenshotSha256 为空是 none，有哈希但没有存证行是 pending，有存证行是 stored。
/// </summary>
public static class AppScreenshotRules
{
    /// <summary>单个文件的字节上限：20 MiB。</summary>
    public const int MaxBytes = 20 * 1024 * 1024;

    /// <summary>像素宽度上限。</summary>
    public const int MaxWidth = 4096;

    /// <summary>像素高度上限。WebP 单边最多 16383 px，更高的长图只能用 JPEG 或 PNG。</summary>
    public const int MaxHeight = 30000;

    /// <summary>上传窗口的默认小时数：结果被接受后 168 小时（7 天）内可以上传。</summary>
    public const int DefaultUploadWindowHours = 168;

    /// <summary>请求参数不合法（taskId、leaseVersion 或 X-Content-Sha256），400。</summary>
    public const string InvalidCode = "APP_SCREENSHOT_INVALID";

    /// <summary>请求体的 SHA-256 与 X-Content-Sha256 不一致（传输损坏，可重传），400。</summary>
    public const string CorruptedCode = "APP_SCREENSHOT_CORRUPTED";

    /// <summary>文件头不是 PNG / JPEG / WebP，415。</summary>
    public const string UnsupportedTypeCode = "APP_SCREENSHOT_UNSUPPORTED_TYPE";

    /// <summary>读不到像素尺寸，或宽度超过 4096 / 高度超过 30000，400。</summary>
    public const string DimensionsExceededCode = "APP_SCREENSHOT_DIMENSIONS_EXCEEDED";

    /// <summary>请求体超过 20 MiB，413。</summary>
    public const string TooLargeCode = "APP_SCREENSHOT_TOO_LARGE";

    /// <summary>迁移 086 未执行，503。</summary>
    public const string SchemaNotMigratedCode = "APP_SCREENSHOT_SCHEMA_NOT_MIGRATED";

    /// <summary>没有该节点在该租约版本上被接受的结果（包括 stale、未提交、别的节点的结果），404。</summary>
    public const string ResultNotFoundCode = "APP_SCREENSHOT_RESULT_NOT_FOUND";

    /// <summary>被接受的结果早于上传窗口，410。</summary>
    public const string UploadWindowClosedCode = "APP_SCREENSHOT_UPLOAD_WINDOW_CLOSED";

    /// <summary>被接受的结果没有声明 screenshotSha256，409。</summary>
    public const string NotDeclaredCode = "APP_SCREENSHOT_NOT_DECLARED";

    /// <summary>文件的 SHA-256 与结果声明的不同（包括已存后上传不同文件），409。</summary>
    public const string HashMismatchCode = "APP_SCREENSHOT_HASH_MISMATCH";

    /// <summary>对象存储写入失败，或同一结果的另一次上传正在写入（等锁超时）；可重试，503。</summary>
    public const string StorageUnavailableCode = "APP_SCREENSHOT_STORAGE_UNAVAILABLE";

    /// <summary>允许保存的格式（按文件头判定）。</summary>
    public static IReadOnlyList<string> ContentTypes { get; } = ["image/png", "image/jpeg", "image/webp"];

    /// <summary>迁移 086 未执行时抛出的异常。</summary>
    public static CollectorStoreException NotMigrated() => new(SchemaNotMigratedCode, "App 长截图存证所需的迁移 086 尚未部署。", 503);

    /// <summary>64 位十六进制（大小写不限）转成小写；其他取值（含 null、空白）返回 null。</summary>
    /// <param name="value">待校验的哈希。</param>
    public static string? NormalizeSha256(string? value)
    {
        if (value is not { Length: 64 }) return null;
        foreach (var ch in value)
            if (!char.IsAsciiHexDigit(ch)) return null;
        return value.ToLowerInvariant();
    }

    /// <summary>
    /// 按文件头识别出的格式与尺寸做校验：只接受 PNG / JPEG / WebP（否则 415 <see cref="UnsupportedTypeCode"/>）；
    /// 读不到尺寸、宽度超过 <see cref="MaxWidth"/> 或高度超过 <see cref="MaxHeight"/> 时 400 <see cref="DimensionsExceededCode"/>。
    /// </summary>
    /// <param name="detected">文件头识别结果；无法识别时为 null。</param>
    /// <returns>格式、宽、高。</returns>
    public static (string ContentType, int Width, int Height) RequireImage((string ContentType, int? Width, int? Height)? detected)
    {
        if (detected is not { } image || !ContentTypes.Contains(image.ContentType, StringComparer.Ordinal))
            throw new CollectorStoreException(UnsupportedTypeCode, "长截图只支持 PNG、JPEG 或 WebP（以文件头为准）。", 415);
        if (image.Width is not { } width || image.Height is not { } height || width < 1 || height < 1 || width > MaxWidth || height > MaxHeight)
            throw new CollectorStoreException(DimensionsExceededCode, $"长截图的像素尺寸读不到或超出上限（宽 ≤ {MaxWidth}、高 ≤ {MaxHeight}）。", 400);
        return (image.ContentType, width, height);
    }

    /// <summary>
    /// 按回答元数据声明的哈希与存证行推导回答详情的 screenshot 块：<paramref name="app"/> 为 null（不是 App 回答或记录尚未到达）时返回 null；
    /// 有存证行为 stored（带格式、字节数、宽高、时间与读取地址），有哈希没有行为 pending，没有哈希为 none。
    /// </summary>
    /// <param name="siteId">品牌工作区标识（拼读取地址）。</param>
    /// <param name="checkId">检测标识。</param>
    /// <param name="app">回答元数据的 app 块。</param>
    /// <param name="stored">存证行；没有时为 null。</param>
    public static AppScreenshotView? View(Guid siteId, Guid checkId, AppAnswerView? app, AppScreenshotRecord? stored)
    {
        if (app is null) return null;
        if (stored is { } row)
            return new AppScreenshotView(AppScreenshotStatus.Stored, row.ContentType, row.ByteSize, row.Width, row.Height, row.StoredAt,
                ReadUrl(siteId, checkId));
        return new AppScreenshotView(string.IsNullOrEmpty(app.ScreenshotSha256) ? AppScreenshotStatus.None : AppScreenshotStatus.Pending,
            null, null, null, null, null, null);
    }

    /// <summary>截图读取接口的相对地址。</summary>
    /// <param name="siteId">品牌工作区标识。</param>
    /// <param name="checkId">检测标识。</param>
    public static string ReadUrl(Guid siteId, Guid checkId) => $"/api/v1/sites/{siteId:D}/monitoring/records/{checkId:D}/screenshot";
}

/// <summary>App 回答长截图存证的状态（不落库，由回答声明的哈希与存证行推导）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AppScreenshotStatus>))]
public enum AppScreenshotStatus
{
    /// <summary>没有截图：结果没有声明 screenshotSha256（含历史回答与不上报截图的旧版采集端）。</summary>
    [JsonStringEnumMemberName("none")]
    None,

    /// <summary>结果已声明哈希，文件还没有上传（上传中、上传失败或采集端不上传）。</summary>
    [JsonStringEnumMemberName("pending")]
    Pending,

    /// <summary>文件已保存，哈希与结果声明的一致。</summary>
    [JsonStringEnumMemberName("stored")]
    Stored,
}

/// <summary>回答详情里的长截图存证。只有 App 回答且已执行迁移 086 时出现。</summary>
/// <param name="Status">存证状态：none（没有截图）、pending（已声明哈希、文件未到）、stored（已保存）。</param>
/// <param name="ContentType">图片格式（image/png、image/jpeg 或 image/webp）；stored 以外为 null。</param>
/// <param name="ByteSize">文件字节数；stored 以外为 null。</param>
/// <param name="Width">像素宽度；stored 以外为 null。</param>
/// <param name="Height">像素高度；stored 以外为 null。</param>
/// <param name="StoredAt">保存时间（UTC）；stored 以外为 null。</param>
/// <param name="Url">图片读取地址（需要登录，按租户隔离，GET 带与详情相同的租户请求头）；stored 以外为 null。</param>
public sealed record AppScreenshotView(AppScreenshotStatus Status, string? ContentType, long? ByteSize, int? Width, int? Height,
    DateTimeOffset? StoredAt, string? Url);

/// <summary>一条已保存的长截图存证（app_answer_screenshots 的一行）。</summary>
/// <param name="TenantId">租户标识。</param>
/// <param name="CheckId">检测标识。</param>
/// <param name="Sha256">文件的 SHA-256（小写十六进制）。</param>
/// <param name="ContentType">图片格式。</param>
/// <param name="ByteSize">字节数。</param>
/// <param name="Width">像素宽度。</param>
/// <param name="Height">像素高度。</param>
/// <param name="StorageKey">对象键 app-screenshots/{tenantId:N}/{checkId:N}。</param>
/// <param name="StoredAt">保存时间（UTC）。</param>
public sealed record AppScreenshotRecord(Guid TenantId, Guid CheckId, string Sha256, string ContentType, long ByteSize, int Width, int Height,
    string StorageKey, DateTimeOffset StoredAt);

/// <summary>节点上传的一张长截图。文件已在接口层完成哈希核对与文件头判定。</summary>
/// <param name="NodeId">令牌对应的节点。</param>
/// <param name="TaskId">采集任务标识。</param>
/// <param name="LeaseVersion">被接受的那次结果提交的租约版本。</param>
/// <param name="Sha256">文件的 SHA-256（小写十六进制，服务端计算）。</param>
/// <param name="ContentType">按文件头判定的格式。</param>
/// <param name="Width">像素宽度。</param>
/// <param name="Height">像素高度。</param>
/// <param name="Content">文件内容。</param>
public sealed record AppScreenshotUploadCommand(string NodeId, Guid TaskId, int LeaseVersion, string Sha256, string ContentType, int Width,
    int Height, ReadOnlyMemory<byte> Content);

/// <summary>上传的处理结果。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AppScreenshotUploadDisposition>))]
public enum AppScreenshotUploadDisposition
{
    /// <summary>本次请求保存了文件。</summary>
    [JsonStringEnumMemberName("stored")]
    Stored,

    /// <summary>同一文件已经保存过，没有再次写入。</summary>
    [JsonStringEnumMemberName("duplicate")]
    Duplicate,
}

/// <summary>上传的处理结果与已保存存证的信息（duplicate 时是此前保存的那一份）。</summary>
/// <param name="Disposition">stored 或 duplicate。</param>
/// <param name="CheckId">检测标识。</param>
/// <param name="Sha256">文件的 SHA-256（小写十六进制）。</param>
/// <param name="ContentType">图片格式。</param>
/// <param name="ByteSize">字节数。</param>
/// <param name="Width">像素宽度。</param>
/// <param name="Height">像素高度。</param>
public sealed record AppScreenshotUploadResult(AppScreenshotUploadDisposition Disposition, Guid CheckId, string Sha256, string ContentType,
    long ByteSize, int Width, int Height);
