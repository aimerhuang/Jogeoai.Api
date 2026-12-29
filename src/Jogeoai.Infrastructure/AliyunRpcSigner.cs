using System.Security.Cryptography;
using System.Text;

namespace Jogeoai.Infrastructure;

/// <summary>
/// 阿里云 OpenAPI 的 ACS3-HMAC-SHA256 请求签名，只支持 RPC 风格（路径固定为 /）。请求和签名由同一份数据生成，
/// 发出的 Host、请求头和请求体因此必然与签名一致。只生成请求，不发送，也不写日志。
/// </summary>
internal static class AliyunRpcSigner
{
    private const string Algorithm = "ACS3-HMAC-SHA256";

    /// <summary>生成已签名的 HTTPS 请求。之后只能再加不参与签名的请求头（如 accept）。</summary>
    /// <param name="method">HTTP 方法。</param>
    /// <param name="host">服务地址，不带协议和端口。</param>
    /// <param name="query">查询参数，没有时为空集合。</param>
    /// <param name="headers">x-acs-action、x-acs-version、x-acs-date、x-acs-signature-nonce，有请求体时还有 content-type；host 与请求体摘要由本方法补上。</param>
    /// <param name="body">请求体，没有时为空数组。</param>
    /// <param name="accessKeyId">AccessKey ID。</param>
    /// <param name="accessKeySecret">AccessKey Secret，只用来计算签名。</param>
    internal static HttpRequestMessage CreateRequest(HttpMethod method, string host, IEnumerable<KeyValuePair<string, string>> query,
        IEnumerable<KeyValuePair<string, string>> headers, byte[] body, string accessKeyId, string accessKeySecret)
    {
        var bodyHash = Hash(body);
        var signed = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["host"] = host, ["x-acs-content-sha256"] = bodyHash };
        foreach (var (name, value) in headers) signed[name.ToLowerInvariant()] = value.Trim();
        var names = string.Join(';', signed.Keys);
        var canonicalQuery = Encode(query);
        var canonicalHeaders = string.Concat(signed.Select(header => $"{header.Key}:{header.Value}\n"));
        var canonicalRequest = $"{method.Method}\n/\n{canonicalQuery}\n{canonicalHeaders}\n{names}\n{bodyHash}";
        var signature = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(accessKeySecret),
            Encoding.UTF8.GetBytes($"{Algorithm}\n{Hash(Encoding.UTF8.GetBytes(canonicalRequest))}")));

        var request = new HttpRequestMessage(method, $"https://{host}/{(canonicalQuery.Length == 0 ? "" : "?")}{canonicalQuery}")
        {
            Content = new ByteArrayContent(body),
        };
        foreach (var (name, value) in signed)
        {
            // Added without validation so that the text on the wire is the text that was signed; typed values may be reformatted.
            if (name == "content-type") request.Content.Headers.TryAddWithoutValidation(name, value);
            else request.Headers.TryAddWithoutValidation(name, value);
        }
        // The key comes from configuration and does need the validation: a line break in it would otherwise start another header.
        request.Headers.Authorization = new(Algorithm, $"Credential={accessKeyId},SignedHeaders={names},Signature={signature}");
        return request;
    }

    /// <summary>按名称排序并按 RFC 3986 编码参数（空格为 %20，* 为 %2A，~ 不变），查询串与表单请求体共用。</summary>
    internal static string Encode(IEnumerable<KeyValuePair<string, string>> parameters) => string.Join('&', parameters
        .OrderBy(parameter => parameter.Key, StringComparer.Ordinal)
        .Select(parameter => $"{Uri.EscapeDataString(parameter.Key)}={Uri.EscapeDataString(parameter.Value)}"));

    private static string Hash(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));
}
