using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jogeoai.Domain;

/// <summary>上报中的时长只接受 JSON 数值，超出整数范围时交给上报逻辑单独拒绝该项。</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AppReportSecondsAttribute() : JsonConverterAttribute(typeof(AppReportSecondsAttribute.Converter))
{
    internal sealed class Converter : JsonConverter<long>
    {
        public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.Number) throw new JsonException("时长必须是 JSON 数值。");
            return reader.TryGetInt64(out var seconds) ? seconds : -1;
        }

        public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
    }
}
