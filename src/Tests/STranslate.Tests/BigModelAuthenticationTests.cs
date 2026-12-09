using System.IdentityModel.Tokens.Jwt;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using STranslate.Plugin.Translate.BigModel;

namespace STranslate.Tests;

/// <summary>
/// 验证 BigModel 插件生成的 JWT 与智谱官方 HTTP 鉴权规范一致。
/// </summary>
public class BigModelAuthenticationTests
{
    private const string ApiKeyId = "test-key-id";
    private const string ApiKeySecret = "0123456789abcdef0123456789abcdef";
    private const int ExpectedExpirationSeconds = 3600;

    /// <summary>
    /// 生成的 JWT 必须使用毫秒级时间戳、官方 claim 名称与 HS256 签名。
    /// </summary>
    [Fact]
    public void GenerateToken_UsesOfficialJwtStructure()
    {
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var token = BigModelAuthenication.GenerateToken($"{ApiKeyId}.{ApiKeySecret}", ExpectedExpirationSeconds);
        var after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);

        Assert.Equal("HS256", jwt.Header.Alg);
        Assert.Equal("SIGN", jwt.Header["sign_type"] as string);
        Assert.Equal(ApiKeyId, jwt.Payload["api_key"] as string);

        var timestamp = Convert.ToInt64(jwt.Payload["timestamp"]);
        var exp = Convert.ToInt64(jwt.Payload["exp"]);
        Assert.InRange(timestamp, before, after);
        Assert.Equal(timestamp + (long)ExpectedExpirationSeconds * 1000, exp);

        var parts = token.Split('.');
        var signingInput = Encoding.UTF8.GetBytes($"{parts[0]}.{parts[1]}");
        var expectedSignature = Base64UrlEncode(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(ApiKeySecret), signingInput));
        Assert.Equal(expectedSignature, parts[2]);
    }

    /// <summary>
    /// 校验与翻译路径应共用同一有效期常量，避免 60 秒与 3600 秒分叉。
    /// </summary>
    [Fact]
    public void DefaultExpiration_IsSharedByAllCallers()
    {
        var field = typeof(BigModelAuthenication).GetField(
            "DefaultExpirationSeconds", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(field);
        Assert.Equal(ExpectedExpirationSeconds, Convert.ToInt32(field.GetValue(null)));
    }

    private static string Base64UrlEncode(byte[] bytes) => Convert.ToBase64String(bytes)
        .TrimEnd('=')
        .Replace('+', '-')
        .Replace('/', '_');
}
