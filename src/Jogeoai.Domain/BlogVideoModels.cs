namespace Jogeoai.Domain;

/// <summary>本站视频上传成功后的媒体信息。</summary>
/// <param name="VideoId">视频标识。</param>
/// <param name="Url">用于正文的站内视频地址。</param>
/// <param name="ContentType">从文件头识别的 MIME 类型。</param>
/// <param name="ByteSize">文件总字节数。</param>
/// <param name="Width">视频宽度，单位为像素。</param>
/// <param name="Height">视频高度，单位为像素。</param>
/// <param name="DurationSeconds">视频时长，单位为秒。</param>
public sealed record BlogVideoUploadResult(Guid VideoId, string Url, string ContentType, long ByteSize,
    int? Width, int? Height, int? DurationSeconds);

/// <summary>视频存储位置、范围读取长度与展示元数据。</summary>
/// <param name="VideoId">视频标识。</param>
/// <param name="StorageKey">对象存储键。</param>
/// <param name="ContentType">视频 MIME 类型。</param>
/// <param name="ByteSize">文件总字节数。</param>
/// <param name="Width">视频宽度，单位为像素。</param>
/// <param name="Height">视频高度，单位为像素。</param>
/// <param name="DurationSeconds">视频时长，单位为秒。</param>
public sealed record BlogVideoRecord(Guid VideoId, string StorageKey, string ContentType, long ByteSize,
    int? Width, int? Height, int? DurationSeconds);
