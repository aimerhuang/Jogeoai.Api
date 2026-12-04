using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>Cloro 网页采集使用的设备。</summary>
public enum CollectionDevice
{
    /// <summary>桌面浏览器。</summary>
    [JsonStringEnumMemberName("desktop")] Desktop,
    /// <summary>移动版网页。</summary>
    [JsonStringEnumMemberName("android")] Android,
}

/// <summary>Cloro 设备在目标键、快照和供应商请求中的约定。</summary>
public static class CloroDeviceRules
{
    /// <summary>设备不受支持时使用的错误码。</summary>
    public const string UnsupportedCode = "DEVICE_NOT_SUPPORTED";
    /// <summary>安卓设备的存储值。</summary>
    public const string Android = "android";
    /// <summary>桌面设备的公开值。</summary>
    public const string Desktop = "desktop";

    /// <summary>判断是否为安卓设备。</summary>
    public static bool IsAndroid(string? device) => string.Equals(device?.Trim(), Android, StringComparison.OrdinalIgnoreCase);

    /// <summary>判断指定目标是否支持移动端网页采集。</summary>
    public static bool SupportsAndroid(string? provider, string? engine)
        => string.Equals(provider, "cloro", StringComparison.OrdinalIgnoreCase)
            && engine?.ToLowerInvariant() is "google-ai-overview" or "google-ai-mode";

    /// <summary>返回持久化值；历史、空值和桌面折叠为空，以保留目标键与快照。</summary>
    public static string? Normalize(string? device) => device?.Trim().ToLowerInvariant() switch
    {
        null or "" or Desktop => null,
        Android => Android,
        _ => throw Unsupported(),
    };

    /// <summary>将公开的设备枚举转换为冻结目标的存储值。</summary>
    public static string? ToStorage(CollectionDevice? device) => device switch
    {
        null or CollectionDevice.Desktop => null,
        CollectionDevice.Android => Android,
        _ => throw Unsupported(),
    };

    /// <summary>校验目标能力并返回设备存储值。</summary>
    public static string? Normalize(string? provider, string? engine, string? device)
    {
        var normalized = Normalize(device);
        if (normalized is not null && !SupportsAndroid(provider, engine)) throw Unsupported();
        return normalized;
    }

    /// <summary>Cloro 历史回答显示桌面；其他提供商无需设备标记。</summary>
    public static string? ViewDevice(string? provider, string? device)
    {
        if (!string.Equals(provider, "cloro", StringComparison.OrdinalIgnoreCase)) return null;
        return IsAndroid(device) ? Android : Desktop;
    }

    /// <summary>返回各 Cloro 引擎接受的移动端请求参数。</summary>
    public static string RequestValue(string engine) => engine.ToLowerInvariant() switch
    {
        "google-ai-overview" => Android,
        "google-ai-mode" => "mobile",
        _ => throw Unsupported(),
    };

    /// <summary>设备值无效或目标不支持该设备。</summary>
    public static CollectorStoreException Unsupported()
        => new(UnsupportedCode, "设备仅支持 desktop 或 android，只有 Cloro 的 Google AI Overview 和 Google AI Mode 支持安卓采集。", 400);
}
