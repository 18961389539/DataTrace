using System.Security.Cryptography;
using System.Text;

namespace DataTrace.Application.Mes;

/// <summary>
/// MES 出站请求 HMAC-SHA256 签名器：
/// 对时间戳、幂等键、接口版本与请求体计算签名，防止消息在传输中被篡改或重放。
/// </summary>
public static class MesRequestSigner
{
    public const string DefaultSignatureHeader = "X-Mes-Signature";
    public const string DefaultTimestampHeader = "X-Mes-Timestamp";
    public const string DefaultInterfaceVersionHeader = "X-Mes-Interface-Version";

    public static (string Timestamp, string Signature) Sign(
        string secret,
        string idempotencyKey,
        string interfaceVersion,
        string payloadJson,
        DateTimeOffset? timestampUtc = null)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new ArgumentException("HMAC 密钥不能为空", nameof(secret));
        }

        var ts = (timestampUtc ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds().ToString();
        var canonical = BuildCanonicalString(ts, idempotencyKey, interfaceVersion, payloadJson);
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical));
        var signature = Convert.ToHexString(hash).ToLowerInvariant();
        return (ts, signature);
    }

    public static bool Verify(
        string secret,
        string timestamp,
        string idempotencyKey,
        string interfaceVersion,
        string payloadJson,
        string signature)
    {
        if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(signature))
        {
            return false;
        }

        var canonical = BuildCanonicalString(timestamp, idempotencyKey, interfaceVersion, payloadJson);
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var expected = hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical));
        byte[] actual;
        try
        {
            actual = Convert.FromHexString(signature.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    private static string BuildCanonicalString(
        string timestamp,
        string idempotencyKey,
        string interfaceVersion,
        string payloadJson)
        => $"{timestamp}\n{idempotencyKey}\n{interfaceVersion}\n{payloadJson}";
}
