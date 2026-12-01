using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>终端管理接口的时间统一使用 UTC、三位毫秒和 Z 后缀。</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AppUtcTimestampAttribute() : JsonConverterAttribute(typeof(AppUtcTimestampAttribute.Converter))
{
    internal sealed class Converter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetDateTimeOffset().ToUniversalTime();

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
            => writer.WriteStringValue(value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
    }
}
