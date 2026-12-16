using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;

namespace Jogeoai.Tests;

/// <summary>
/// App 回答长截图存证（迁移 086）的纯规则：哈希格式、按文件头判定格式与尺寸、对象键前缀、状态推导与上传窗口配置。不连数据库。
/// </summary>
public sealed class AppScreenshotRulesTests
{
    /// <summary>测试用的最小图片文件头：只够 <see cref="ContentImageSniffer"/> 读出格式与尺寸，后面跟一段区分文件的填充。</summary>
    internal static class Images
    {
        public static byte[] Png(int width, int height, string salt = "")
        {
            var head = new byte[24];
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0x0D, (byte)'I', (byte)'H', (byte)'D', (byte)'R' }.CopyTo(head, 0);
            BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(16), width);
            BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(20), height);
            return [.. head, .. Encoding.ASCII.GetBytes("png-body-" + salt)];
        }

        public static byte[] Jpeg(int width, int height, string salt = "")
        {
            var head = new byte[] { 0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x11, 0x08, 0, 0, 0, 0, 0x03, 0x01 };
            BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(7), (ushort)height);
            BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(9), (ushort)width);
            return [.. head, .. Encoding.ASCII.GetBytes("jpeg-body-" + salt)];
        }

        public static byte[] Webp(int width, int height, string salt = "")
        {
            var head = new byte[30];
            Encoding.ASCII.GetBytes("RIFF").CopyTo(head, 0);
            Encoding.ASCII.GetBytes("WEBPVP8X").CopyTo(head, 8);
            void Write24(int offset, int value) { head[offset] = (byte)value; head[offset + 1] = (byte)(value >> 8); head[offset + 2] = (byte)(value >> 16); }
            Write24(24, width - 1);
            Write24(27, height - 1);
            return [.. head, .. Encoding.ASCII.GetBytes("webp-body-" + salt)];
        }

        public static byte[] Gif(int width, int height)
        {
            var head = new byte[10];
            Encoding.ASCII.GetBytes("GIF89a").CopyTo(head, 0);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(6), (ushort)width);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(8), (ushort)height);
            return [.. head, 0, 0, 0, 0];
        }

        public static string Sha(byte[] content) => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
    }

    [Fact]
    public void Sha256IsSixtyFourHexDigitsAndIsLowerCased()
    {
        var upper = new string('A', 64);
        Assert.Equal(new string('a', 64), AppScreenshotRules.NormalizeSha256(upper));
        Assert.Equal(Images.Sha([1, 2, 3]), AppScreenshotRules.NormalizeSha256(Images.Sha([1, 2, 3])));
        foreach (var bad in new[] { null, "", new string('a', 63), new string('a', 65), new string('g', 64), " " + new string('a', 63) })
            Assert.Null(AppScreenshotRules.NormalizeSha256(bad));
    }

    [Fact]
    public void TheFormatComesFromTheFileHeaderAndOnlyPngJpegAndWebpAreAccepted()
    {
        Assert.Equal(("image/png", 1080, 30000), AppScreenshotRules.RequireImage(ContentImageSniffer.Detect(Images.Png(1080, 30000))));
        Assert.Equal(("image/jpeg", 1080, 29999), AppScreenshotRules.RequireImage(ContentImageSniffer.Detect(Images.Jpeg(1080, 29999))));
        Assert.Equal(("image/webp", 1080, 16383), AppScreenshotRules.RequireImage(ContentImageSniffer.Detect(Images.Webp(1080, 16383))));

        static void Rejected(byte[] content, string code, int status)
        {
            var error = Assert.Throws<CollectorStoreException>(() => AppScreenshotRules.RequireImage(ContentImageSniffer.Detect(content)));
            Assert.Equal((code, status), (error.Code, error.StatusCode));
        }

        // GIF is recognised by the sniffer but is not a screenshot format; text renamed to .png is not an image at all.
        Rejected(Images.Gif(100, 100), AppScreenshotRules.UnsupportedTypeCode, 415);
        Rejected(Encoding.ASCII.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'></svg>"), AppScreenshotRules.UnsupportedTypeCode, 415);
        Rejected([], AppScreenshotRules.UnsupportedTypeCode, 415);
        Rejected(Images.Png(1080, 30001), AppScreenshotRules.DimensionsExceededCode, 400);
        Rejected(Images.Jpeg(4097, 2000), AppScreenshotRules.DimensionsExceededCode, 400);
        Rejected(Images.Png(0, 100), AppScreenshotRules.DimensionsExceededCode, 400);
        // A JPEG without a frame header has no readable size.
        Rejected([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00], AppScreenshotRules.DimensionsExceededCode, 400);
    }

    [Fact]
    public void ObjectKeysUseTheirOwnPrefixAndAreAcceptedByPutAt()
    {
        var (tenant, check) = (Guid.NewGuid(), Guid.NewGuid());
        var key = AppScreenshotKeys.For(tenant, check);
        Assert.Equal($"app-screenshots/{tenant:N}/{check:N}", key);
        Assert.True(AppScreenshotKeys.IsValid(key));
        Assert.True(ServerObjectKeys.IsValid(key));
        foreach (var bad in new[] { null, "", "app-screenshots/", $"app-screenshots/{tenant:N}", $"app-screenshots/{tenant:N}/{check:N}/x",
                     $"app-screenshots/{tenant:D}/{check:N}", $"app-screenshots/../{check:N}", $"content-images/{tenant:N}/{check:N}x" })
            Assert.False(AppScreenshotKeys.IsValid(bad));
        // The other prefixes are unchanged and do not overlap with this one.
        Assert.True(ServerObjectKeys.IsValid(ContentImageKeys.For(tenant, check)));
        Assert.False(AppScreenshotKeys.IsValid(ContentImageKeys.For(tenant, check)));
        Assert.False(ContentImageKeys.IsValid(key));
    }

    private static AppAnswerView App(string? sha) => new("AI_Apps_4KB", "15", "com.example.app", "1.0", AppVisibleState.On, AppVisibleState.Off,
        AppCitationsStatus.Absent, null, 0, 0, false, sha, 1);

    [Fact]
    public void TheStatusIsDerivedFromTheDeclaredHashAndTheStoredRow()
    {
        var (site, check) = (Guid.NewGuid(), Guid.NewGuid());
        Assert.Null(AppScreenshotRules.View(site, check, null, null));
        Assert.Equal(new AppScreenshotView(AppScreenshotStatus.None, null, null, null, null, null, null),
            AppScreenshotRules.View(site, check, App(null), null));
        Assert.Equal(new AppScreenshotView(AppScreenshotStatus.Pending, null, null, null, null, null, null),
            AppScreenshotRules.View(site, check, App(new string('a', 64)), null));
        var at = DateTimeOffset.UtcNow;
        var row = new AppScreenshotRecord(Guid.NewGuid(), check, new string('a', 64), "image/webp", 1234, 1080, 14230, "k", at);
        Assert.Equal(new AppScreenshotView(AppScreenshotStatus.Stored, "image/webp", 1234, 1080, 14230, at,
                $"/api/v1/sites/{site}/monitoring/records/{check}/screenshot"),
            AppScreenshotRules.View(site, check, App(new string('a', 64)), row));
    }

    [Fact]
    public void TheUploadWindowDefaultsTo168HoursAndRejectsInvalidConfiguration()
    {
        Assert.Equal(168, AppScreenshotOptions.ParseUploadWindowHours(null));
        Assert.Equal(168, AppScreenshotOptions.ParseUploadWindowHours(" "));
        Assert.Equal(1, AppScreenshotOptions.ParseUploadWindowHours("1"));
        Assert.Equal(8760, AppScreenshotOptions.ParseUploadWindowHours("8760"));
        foreach (var bad in new[] { "0", "8761", "-1", "7d", "1.5" })
        {
            var error = Assert.Throws<InvalidOperationException>(() => AppScreenshotOptions.ParseUploadWindowHours(bad));
            Assert.Equal("AppChannel:Screenshot:UploadWindowHours 必须是 1–8760 之间的整数。", error.Message);
        }
        Assert.Equal(168, new AppScreenshotOptions { UploadWindowHours = 0 }.EffectiveUploadWindowHours());
        Assert.Equal(168, new AppChannelOptions().Screenshot.EffectiveUploadWindowHours());
    }
}
