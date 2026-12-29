using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jogeoai.Tests;

/// <summary>
/// 阿里云人机验证的服务端校验（<see cref="AliyunHumanVerifier"/>、<see cref="AliyunRpcSigner"/>、<see cref="FreeCheckCaptchaOptions"/>）。
/// 由进程内的 <see cref="HttpMessageHandler"/> 替身应答，不访问网络。覆盖官方签名向量、实际发出的请求（重新计算签名核对）、每种应答的结论与日志级别、
/// 只对内部错误重试一次、超时、连接失败、访客取消、应答大小上限与配置校验；每次调用都核对日志里没有验证参数和密钥。
/// </summary>
public sealed class AliyunHumanVerifierTests
{
    private const string Scene = "scene-1k2j";
    private const string KeyId = "test-access-key-id";
    private const string Secret = "test-access-key-secret";

    // TOKENMARK survives percent-encoding, so a leak shows up in whatever form the parameter is logged.
    private const string Token = """{"sceneId":"scene-1k2j","deviceToken":"TOKENMARK+b/c==","data":"1&2=3 *~中😀%2B"}""";

    private static readonly DateTimeOffset Now = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Fact]
    public async Task TheSignatureMatchesTheVendorsFixedExample()
    {
        using var request = AliyunRpcSigner.CreateRequest(HttpMethod.Post, "ecs.cn-shanghai.aliyuncs.com",
            [new("RegionId", "cn-shanghai"), new("ImageId", "win2019_1809_x64_dtc_zh-cn_40G_alibase_20230811.vhd")],
            [
                new("x-acs-version", "2014-05-26"), new("X-Acs-Action", " RunInstances "), new("x-acs-date", "2023-10-26T10:22:32Z"),
                new("x-acs-signature-nonce", "3156853299f313e23d1673dc12e1703d"),
            ], [], "YourAccessKeyId", "YourAccessKeySecret");
        var sent = await Sent.FromAsync(request);

        Assert.Equal("https://ecs.cn-shanghai.aliyuncs.com/?ImageId=win2019_1809_x64_dtc_zh-cn_40G_alibase_20230811.vhd&RegionId=cn-shanghai", sent.Url.AbsoluteUri);
        const string authorization = "ACS3-HMAC-SHA256 Credential=YourAccessKeyId,"
            + "SignedHeaders=host;x-acs-action;x-acs-content-sha256;x-acs-date;x-acs-signature-nonce;x-acs-version,"
            + "Signature=06563a9e1b43f5dfe96b81484da74bceab24a1d853912eee15083a6f0f3283c0";
        Assert.Equal(authorization, sent.Headers["authorization"]);
        // The recomputation that the other tests rely on reproduces the documented intermediate value as well.
        Assert.Equal(("7ea06492da5221eba5297e897ce16e55f964061054b7695beedaac1145b1e259", authorization), Recompute(sent, "YourAccessKeyId", "YourAccessKeySecret"));
    }

    [Fact]
    public async Task TheParameterTravelsUnchangedInASignedFormPost()
    {
        var vendor = new FakeVendor(Answer(200, "Success", true, "T001"));
        Assert.Equal(HumanVerificationOutcome.Passed, await vendor.VerifyAsync());

        var sent = Assert.Single(vendor.Requests);
        Assert.Equal(("POST", "https://captcha.cn-shanghai.aliyuncs.com/"), (sent.Method, sent.Url.AbsoluteUri));
        var body = Encoding.ASCII.GetString(sent.Body);
        Assert.Equal("CaptchaVerifyParam=%7B%22sceneId%22%3A%22scene-1k2j%22%2C%22deviceToken%22%3A%22TOKENMARK%2Bb%2Fc%3D%3D%22%2C%22data%22%3A%22"
            + "1%262%3D3%20%2A~%E4%B8%AD%F0%9F%98%80%252B%22%7D&SceneId=scene-1k2j", body);
        Assert.Equal(Token, QueryHelpers.ParseQuery(body)["CaptchaVerifyParam"]);

        Assert.Equal(["accept", "authorization", "content-type", "host", "x-acs-action", "x-acs-content-sha256", "x-acs-date", "x-acs-signature-nonce", "x-acs-version"],
            sent.Headers.Keys);
        Assert.Equal("captcha.cn-shanghai.aliyuncs.com", sent.Headers["host"]);
        Assert.Equal("application/x-www-form-urlencoded", sent.Headers["content-type"]);
        Assert.Equal("application/json", sent.Headers["accept"]);
        Assert.Equal("VerifyIntelligentCaptcha", sent.Headers["x-acs-action"]);
        Assert.Equal("2023-03-05", sent.Headers["x-acs-version"]);
        Assert.Equal("2026-01-02T03:04:05Z", sent.Headers["x-acs-date"]);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(sent.Body)), sent.Headers["x-acs-content-sha256"]);
        Assert.Matches("^[0-9a-f]{32}$", sent.Headers["x-acs-signature-nonce"]);
        Assert.StartsWith($"ACS3-HMAC-SHA256 Credential={KeyId},SignedHeaders="
            + "content-type;host;x-acs-action;x-acs-content-sha256;x-acs-date;x-acs-signature-nonce;x-acs-version,", sent.Headers["authorization"], StringComparison.Ordinal);
        Assert.Equal(Recompute(sent, KeyId, Secret).Authorization, sent.Headers["authorization"]);
    }

    [Theory]
    [InlineData("cn", "captcha.cn-shanghai.aliyuncs.com")]
    [InlineData("sgp", "captcha.ap-southeast-1.aliyuncs.com")]
    public async Task TheRegionDecidesTheEndpoint(string region, string host)
    {
        var vendor = new FakeVendor(Answer(200, "Success", true, "T001"));
        vendor.Options.Region = region;
        Assert.Equal(HumanVerificationOutcome.Passed, await vendor.VerifyAsync());
        var sent = Assert.Single(vendor.Requests);
        Assert.Equal((host, host), (sent.Url.Host, sent.Headers["host"]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \r\n\t")]
    public async Task AMissingParameterIsRejectedWithoutACall(string? token) =>
        Assert.Equal(HumanVerificationOutcome.Rejected, await new FakeVendor().VerifyAsync(token));

    [Fact]
    public async Task OnlyAnAbsurdlyLongParameterIsRejectedWithoutACall()
    {
        Assert.Equal(HumanVerificationOutcome.Rejected, await new FakeVendor().VerifyAsync(new string('a', 12 * 1024 + 1)));
        Assert.Equal(HumanVerificationOutcome.Passed, await new FakeVendor(Answer(200, "Success", true, "T001")).VerifyAsync(new string('a', 12 * 1024)));
    }

    [Fact]
    public async Task AParameterThatIsNotValidTextStillGetsAVerdict()
    {
        var vendor = new FakeVendor(Answer(200, "Success", false, "F003"));
        Assert.Equal(HumanVerificationOutcome.Rejected, await vendor.VerifyAsync("a\ud800b\0"));
        Assert.StartsWith("CaptchaVerifyParam=a%EF%BF%BDb%00&", Encoding.ASCII.GetString(Assert.Single(vendor.Requests).Body), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(200, "Success", true, "T001", HumanVerificationOutcome.Passed, LogLevel.Debug)]
    [InlineData(200, "Success", true, "T002", HumanVerificationOutcome.Passed, LogLevel.Information)] // the vendor's overload pass
    [InlineData(200, "Success", true, "T005", HumanVerificationOutcome.Passed, LogLevel.Information)] // test mode in the console
    [InlineData(200, "Success", false, "F001", HumanVerificationOutcome.Rejected, LogLevel.Information)]
    [InlineData(200, "Success", false, "F002", HumanVerificationOutcome.Rejected, LogLevel.Information)] // how garbage is documented to be answered
    [InlineData(200, "Success", false, "F003", HumanVerificationOutcome.Rejected, LogLevel.Information)]
    [InlineData(200, "Success", false, "F008", HumanVerificationOutcome.Rejected, LogLevel.Information)] // used before
    [InlineData(200, "Success", false, "F012", HumanVerificationOutcome.Rejected, LogLevel.Information)] // another scene
    [InlineData(400, "MissingParameter", null, null, HumanVerificationOutcome.Rejected, LogLevel.Information)]
    [InlineData(401, "InvalidParameter", null, null, HumanVerificationOutcome.Rejected, LogLevel.Information)] // 401 is documented, and not about our key
    [InlineData(403, "InvalidParameter", null, null, HumanVerificationOutcome.Rejected, LogLevel.Information)]
    [InlineData(200, "InvalidParameter", null, null, HumanVerificationOutcome.Rejected, LogLevel.Information)]
    [InlineData(400, "MissingCaptchaVerifyParam", null, null, HumanVerificationOutcome.Rejected, LogLevel.Information)]
    [InlineData(400, "InvalidCaptchaVerifyParam.LengthLimit", null, null, HumanVerificationOutcome.Rejected, LogLevel.Information)]
    [InlineData(400, "SomethingNew", null, null, HumanVerificationOutcome.Rejected, LogLevel.Information)]
    [InlineData(200, "Success", null, null, HumanVerificationOutcome.Unavailable, LogLevel.Warning)] // incomplete
    [InlineData(400, "Throttling.User", null, null, HumanVerificationOutcome.Unavailable, LogLevel.Warning)]
    [InlineData(400, "Throttling.API", null, null, HumanVerificationOutcome.Unavailable, LogLevel.Warning)]
    [InlineData(429, "Whatever", null, null, HumanVerificationOutcome.Unavailable, LogLevel.Warning)]
    [InlineData(403, "Forbidden.AccountAccessDenied", null, null, HumanVerificationOutcome.Unavailable, LogLevel.Error)] // not opened, or overdue
    [InlineData(403, "Forbidden.RAMUserAccessDenied", false, null, HumanVerificationOutcome.Unavailable, LogLevel.Error)] // a default value, not a verdict
    [InlineData(403, "NoPermission", null, null, HumanVerificationOutcome.Unavailable, LogLevel.Error)]
    [InlineData(404, "InvalidAccessKeyId.NotFound", null, null, HumanVerificationOutcome.Unavailable, LogLevel.Error)]
    [InlineData(400, "InvalidAccessKeyId.Inactive", null, null, HumanVerificationOutcome.Unavailable, LogLevel.Error)]
    [InlineData(400, "MissingAccessKeyId", null, null, HumanVerificationOutcome.Unavailable, LogLevel.Error)]
    [InlineData(400, "InvalidAccessKeySecret", null, null, HumanVerificationOutcome.Unavailable, LogLevel.Error)]
    [InlineData(400, "MissingHeader", null, null, HumanVerificationOutcome.Unavailable, LogLevel.Error)] // a temporary key without its security token
    [InlineData(400, "SignatureDoesNotMatch", null, null, HumanVerificationOutcome.Unavailable, LogLevel.Error)]
    [InlineData(400, "SignatureNotMatch", null, null, HumanVerificationOutcome.Unavailable, LogLevel.Error)]
    [InlineData(400, "SignatureNonceUsed", null, null, HumanVerificationOutcome.Unavailable, LogLevel.Error)]
    [InlineData(400, "IncompleteSignature", null, null, HumanVerificationOutcome.Unavailable, LogLevel.Error)]
    [InlineData(400, "InvalidTimeStamp.Expired", null, null, HumanVerificationOutcome.Unavailable, LogLevel.Error)] // our clock is wrong
    [InlineData(400, "InvalidVersion", null, null, HumanVerificationOutcome.Unavailable, LogLevel.Error)]
    [InlineData(404, "InvalidAction.NotFound", null, null, HumanVerificationOutcome.Unavailable, LogLevel.Error)]
    [InlineData(404, "InvalidApi.NotFound", null, null, HumanVerificationOutcome.Unavailable, LogLevel.Error)]
    [InlineData(400, "InvalidSignature", null, null, HumanVerificationOutcome.Unavailable, LogLevel.Error)]
    public async Task TheVendorsCodeAndVerdictDecide(int status, string code, bool? verdict, string? verifyCode, HumanVerificationOutcome expected, LogLevel level)
    {
        var vendor = new FakeVendor(Answer(status, code, verdict, verifyCode));
        Assert.Equal(expected, await vendor.VerifyAsync());
        vendor.AssertLogged(level, $"HumanVerification{expected} status={status} code={code} verifyCode={verifyCode ?? "-"}");
    }

    [Theory]
    [InlineData(200, "", HumanVerificationOutcome.Unavailable, LogLevel.Warning)]
    [InlineData(200, "<html>busy</html>", HumanVerificationOutcome.Unavailable, LogLevel.Warning)]
    [InlineData(200, "null", HumanVerificationOutcome.Unavailable, LogLevel.Warning)]
    [InlineData(200, "[]", HumanVerificationOutcome.Unavailable, LogLevel.Warning)]
    [InlineData(200, "{}", HumanVerificationOutcome.Unavailable, LogLevel.Warning)]
    [InlineData(200, """{"Result":true}""", HumanVerificationOutcome.Unavailable, LogLevel.Warning)]
    [InlineData(200, """{"Result":{"VerifyResult":"true"}}""", HumanVerificationOutcome.Unavailable, LogLevel.Warning)]
    [InlineData(200, """{"Code":"Success","Result":{"VerifyResult":tr""", HumanVerificationOutcome.Unavailable, LogLevel.Warning)]
    [InlineData(200, "{\"Code\":\"\u00ff\",\"Result\":{\"VerifyResult\":true}}", HumanVerificationOutcome.Unavailable, LogLevel.Warning)] // not UTF-8
    [InlineData(307, "", HumanVerificationOutcome.Unavailable, LogLevel.Warning)]
    [InlineData(408, "", HumanVerificationOutcome.Unavailable, LogLevel.Warning)]
    [InlineData(429, "slow down", HumanVerificationOutcome.Unavailable, LogLevel.Warning)]
    [InlineData(401, "", HumanVerificationOutcome.Unavailable, LogLevel.Error)]
    [InlineData(403, "<html>denied</html>", HumanVerificationOutcome.Unavailable, LogLevel.Error)]
    [InlineData(400, "", HumanVerificationOutcome.Rejected, LogLevel.Information)]
    [InlineData(400, "{\"Code\":\"\u00ff\"}", HumanVerificationOutcome.Rejected, LogLevel.Information)]
    [InlineData(400, """{"Code":"not a code\nTOKENMARK"}""", HumanVerificationOutcome.Rejected, LogLevel.Information)]
    [InlineData(405, "<html>blocked TOKENMARK</html>", HumanVerificationOutcome.Rejected, LogLevel.Information)] // what a web firewall answers to a suspicious body
    [InlineData(413, "", HumanVerificationOutcome.Rejected, LogLevel.Information)]
    public async Task AnUnreadableAnswerIsJudgedByItsStatusAlone(int status, string body, HumanVerificationOutcome expected, LogLevel level)
    {
        var vendor = new FakeVendor(Answer(status, Encoding.Latin1.GetBytes(body)));
        Assert.Equal(expected, await vendor.VerifyAsync());
        vendor.AssertLogged(level, $"HumanVerification{expected} status={status} code=- verifyCode=-");
    }

    [Theory]
    [InlineData(500, """{"Code":"InternalError"}""")]
    [InlineData(200, """{"Code":"InternalError","Result":{"VerifyResult":false}}""")] // no verdict: the check itself failed
    [InlineData(503, "<html>unavailable</html>")]
    public async Task AnInternalErrorIsRetriedOnceWithAFreshSignature(int status, string body)
    {
        var failure = Answer(status, Encoding.UTF8.GetBytes(body));
        var recovered = new FakeVendor(failure, Answer(200, "Success", true, "T001"));
        Assert.Equal(HumanVerificationOutcome.Passed, await recovered.VerifyAsync());
        recovered.AssertLogged(LogLevel.Debug, "HumanVerificationPassed status=200 code=Success verifyCode=T001");
        Assert.Equal(2, recovered.Requests.Count);
        Assert.Equal(recovered.Requests[0].Body, recovered.Requests[1].Body);
        Assert.NotEqual(recovered.Requests[0].Headers["x-acs-signature-nonce"], recovered.Requests[1].Headers["x-acs-signature-nonce"]);
        Assert.All(recovered.Requests, sent => Assert.Equal(Recompute(sent, KeyId, Secret).Authorization, sent.Headers["authorization"]));

        var refused = new FakeVendor(failure, Answer(200, "Success", false, "F001"));
        Assert.Equal(HumanVerificationOutcome.Rejected, await refused.VerifyAsync());

        var down = new FakeVendor(failure, failure);
        Assert.Equal(HumanVerificationOutcome.Unavailable, await down.VerifyAsync());
        down.AssertLogged(LogLevel.Warning, $"HumanVerificationUnavailable status={status} code={(status == 503 ? "-" : "InternalError")} verifyCode=-");
    }

    [Fact]
    public async Task AParameterErrorIsARefusalEvenWhenItArrivesAsAServerError()
    {
        var answer = Answer(500, "InvalidParameter", null, null);
        var vendor = new FakeVendor(answer, answer);
        Assert.Equal(HumanVerificationOutcome.Rejected, await vendor.VerifyAsync());
        vendor.AssertLogged(LogLevel.Information, "HumanVerificationRejected status=500 code=InvalidParameter verifyCode=-");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATimeoutLetsTheVisitorThroughWithoutARetry(bool headersArrive)
    {
        // Every timer of this clock fires at once.
        var clock = new VirtualTimeProvider(Now);
        var vendor = new FakeVendor(async ct =>
        {
            if (!headersArrive) await Task.Delay(Timeout.Infinite, ct);
            return new() { Content = new StreamedContent((_, reading) => Task.Delay(Timeout.Infinite, reading)) };
        }) { Clock = clock };
        Assert.Equal(HumanVerificationOutcome.Unavailable, await vendor.VerifyAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal([TimeSpan.FromSeconds(3)], clock.Delays);
        vendor.AssertLogged(LogLevel.Warning, "HumanVerificationUnavailable error=TaskCanceledException");
    }

    [Fact]
    public async Task ConnectionFailuresLetTheVisitorThroughWithoutARetry()
    {
        Exception[] failures =
        [
            new HttpRequestException(HttpRequestError.NameResolutionError, $"no such host {Token}"),
            new HttpRequestException(HttpRequestError.SecureConnectionError, "TLS", new AuthenticationException(Secret)),
            new HttpRequestException(HttpRequestError.ConnectionError, "refused", new SocketException()),
            new IOException($"connection reset after {Token}"),
        ];
        foreach (var failure in failures)
        {
            var vendor = new FakeVendor(_ => throw failure);
            Assert.Equal(HumanVerificationOutcome.Unavailable, await vendor.VerifyAsync());
            vendor.AssertLogged(LogLevel.Warning, $"HumanVerificationUnavailable error={failure.GetType().Name}");
        }
    }

    [Fact]
    public async Task AKeyThatCannotBeSentIsReportedAsOurProblem()
    {
        var vendor = new FakeVendor();
        vendor.Options.AccessKeyId = $"{KeyId}\r\nx-other: 1";
        Assert.Equal(HumanVerificationOutcome.Unavailable, await vendor.VerifyAsync());
        vendor.AssertLogged(LogLevel.Error, "HumanVerificationUnavailable error=FormatException");
    }

    [Fact]
    public async Task TheVisitorsCancellationIsNeitherAnOutageNorAVerdict()
    {
        using var visitor = new CancellationTokenSource();
        Func<CancellationToken, Task<HttpResponseMessage>>[] aborted =
        [
            async ct => { await visitor.CancelAsync(); await Task.Delay(Timeout.Infinite, ct); return new(); },
            _ => throw new IOException("the transport reports the abort in its own way"),
        ];
        foreach (var answer in aborted)
        {
            var vendor = new FakeVendor(answer);
            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => vendor.VerifyAsync(ct: visitor.Token));
            Assert.Equal(visitor.Token, exception.CancellationToken);
            Assert.Empty(vendor.Log.Entries);
        }
    }

    [Fact]
    public async Task AnEndlessAnswerIsCutOff()
    {
        var accepted = 0;
        var vendor = new FakeVendor(_ => Task.FromResult(new HttpResponseMessage
        {
            Content = new StreamedContent(async (stream, reading) =>
            {
                // Ends far beyond the limit, so that a missing limit fails the test instead of exhausting the memory.
                for (var chunk = new byte[16 * 1024]; accepted < 8 * 1024 * 1024; accepted += chunk.Length) await stream.WriteAsync(chunk, reading);
            }),
        }));
        Assert.Equal(HumanVerificationOutcome.Unavailable, await vendor.VerifyAsync());
        Assert.InRange(accepted, 1, 256 * 1024);
        vendor.AssertLogged(LogLevel.Warning, "HumanVerificationUnavailable error=HttpRequestException");
    }

    [Fact]
    public async Task ALongEchoCannotHideAVerdict()
    {
        // The longest parameter, made of a character that takes six bytes in JSON, comes back three times.
        var token = new string('<', 12 * 1024);
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            RequestId = token, Message = token, Result = new { CertifyId = token, VerifyResult = false, VerifyCode = "F003" },
        });
        Assert.InRange(body.Length, 3 * 6 * token.Length, 256 * 1024);
        Assert.Equal(HumanVerificationOutcome.Rejected, await new FakeVendor(Answer(200, body)).VerifyAsync(token));
    }

    [Fact]
    public void TheClientGetsThePublicParametersOnly() =>
        Assert.Equal(new FreeCheckCaptchaView("aliyun", Scene, "prefix-9z", "cn"), new FakeVendor().Verifier.ClientParameters);

    [Theory]
    [InlineData("none", "", "", "cn", "", "", true)]
    [InlineData("none", "", "", "elsewhere", "", "", true)]
    [InlineData("aliyun", "scene", "prefix", "cn", "id", "secret", true)]
    [InlineData("aliyun", "scene", "prefix", "sgp", "id", "secret", true)]
    [InlineData("aliyun", "", "prefix", "cn", "id", "secret", false)]
    [InlineData("aliyun", "scene", " ", "cn", "id", "secret", false)]
    [InlineData("aliyun", "scene", "prefix", "cn", "", "secret", false)]
    [InlineData("aliyun", "scene", "prefix", "cn", "id", "\t", false)]
    [InlineData("aliyun", "scene", "prefix", "", "id", "secret", false)]
    [InlineData("aliyun", "scene", "prefix", "CN", "id", "secret", false)]
    [InlineData("aliyun", "scene", "prefix", "cn-shanghai", "id", "secret", false)]
    [InlineData("Aliyun", "scene", "prefix", "cn", "id", "secret", false)]
    [InlineData("NONE", "", "", "cn", "", "", false)]
    [InlineData("", "", "", "cn", "", "", false)]
    [InlineData("turnstile", "scene", "prefix", "cn", "id", "secret", false)]
    public void TheConfigurationIsValidated(string provider, string scene, string prefix, string region, string keyId, string secret, bool valid) =>
        Assert.Equal(valid, new FreeCheckCaptchaOptions
        {
            Provider = provider, SceneId = scene, Prefix = prefix, Region = region, AccessKeyId = keyId, AccessKeySecret = secret,
        }.IsValid());

    [Fact]
    public void VerificationIsOffByDefault()
    {
        var options = new FreeCheckCaptchaOptions();
        Assert.Equal((FreeCheckCaptchaOptions.None, true), (options.Provider, options.IsValid()));
    }

    private static Func<CancellationToken, Task<HttpResponseMessage>> Answer(int status, byte[] body) =>
        _ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent(body) });

    /// <summary>官方格式的应答；说明文字和 CertifyId 里带着提交的参数，用来核对它们不会进日志。</summary>
    private static Func<CancellationToken, Task<HttpResponseMessage>> Answer(int status, string code, bool? verdict, string? verifyCode) =>
        Answer(status, JsonSerializer.SerializeToUtf8Bytes(new
        {
            RequestId = "01A2AC26-E723-5B75-8AB3-2A43C8318AB2",
            Code = code,
            Message = $"about {Token}",
            Success = code == "Success",
            Result = verdict is null ? null : new { VerifyResult = verdict, VerifyCode = verifyCode, CertifyId = Token },
        }));

    /// <summary>按官方文档由实际发出的内容重新计算签名，不使用被测代码。</summary>
    private static (string CanonicalRequestHash, string Authorization) Recompute(Sent sent, string keyId, string secret)
    {
        static string Hash(byte[] content) => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        var lines = new List<string> { sent.Method, "/", sent.Url.Query.TrimStart('?') };
        var names = sent.Headers.Keys.Where(name => name is "host" or "content-type" || name.StartsWith("x-acs-", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToArray();
        lines.AddRange(names.Select(name => $"{name}:{sent.Headers[name].Trim()}"));
        lines.AddRange(["", string.Join(';', names), Hash(sent.Body)]);
        var canonicalRequestHash = Hash(Encoding.UTF8.GetBytes(string.Join('\n', lines)));
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var signature = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes("ACS3-HMAC-SHA256\n" + canonicalRequestHash))).ToLowerInvariant();
        return (canonicalRequestHash, $"ACS3-HMAC-SHA256 Credential={keyId},SignedHeaders={string.Join(';', names)},Signature={signature}");
    }

    /// <summary>实际交给传输层的请求；请求头名称为小写，值是原文。</summary>
    private sealed record Sent(string Method, Uri Url, SortedDictionary<string, string> Headers, byte[] Body)
    {
        internal static async Task<Sent> FromAsync(HttpRequestMessage request)
        {
            var headers = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, value) in request.Headers.NonValidated.Concat(request.Content!.Headers.NonValidated)) headers.Add(name.ToLowerInvariant(), value.ToString());
            return new(request.Method.Method, request.RequestUri!, headers, await request.Content.ReadAsByteArrayAsync());
        }
    }

    /// <summary>边生成边写出的应答体。</summary>
    private sealed class StreamedContent(Func<Stream, CancellationToken, Task> write) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => write(stream, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) => write(stream, cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>假的阿里云：依次给出预设的应答，并记下收到的请求。调用次数必须与预设的应答数相同。</summary>
    private sealed class FakeVendor(params Func<CancellationToken, Task<HttpResponseMessage>>[] answers) : HttpMessageHandler, IHttpClientFactory
    {
        internal List<Sent> Requests { get; } = [];

        internal AdminUsersSql.CapturingLogger<AliyunHumanVerifier> Log { get; } = new();

        internal FreeCheckCaptchaOptions Options { get; } = new()
        {
            Provider = FreeCheckCaptchaOptions.Aliyun, SceneId = Scene, Prefix = "prefix-9z", AccessKeyId = KeyId, AccessKeySecret = Secret,
        };

        internal TimeProvider Clock { get; init; } = new FixedClock(Now);

        internal AliyunHumanVerifier Verifier => new(this, new OptionsWrapper<FreeCheckCaptchaOptions>(Options), Clock, Log);

        internal async Task<HumanVerificationOutcome> VerifyAsync(string? token = Token, CancellationToken ct = default)
        {
            try { return await Verifier.VerifyAsync(token, ct); }
            finally
            {
                Assert.Equal(answers.Length, Requests.Count);
                Assert.All(Log.Entries, entry => Assert.DoesNotMatch($"TOKENMARK|{KeyId}|{Secret}|\n", entry.Text));
            }
        }

        internal void AssertLogged(LogLevel level, string text)
        {
            var entry = Assert.Single(Log.Entries);
            Assert.Equal((level, text), (entry.Level, entry.Text[..entry.Text.IndexOf(" | ", StringComparison.Ordinal)]));
            Assert.Equal(level >= LogLevel.Warning ? new EventId(4402, "HumanVerificationUnavailable") : default, entry.EventId);
        }

        public HttpClient CreateClient(string name)
        {
            Assert.Equal(AliyunHumanVerifier.ClientName, name);
            return new(this, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(await Sent.FromAsync(request));
            return await answers[Requests.Count - 1](cancellationToken);
        }
    }
}
