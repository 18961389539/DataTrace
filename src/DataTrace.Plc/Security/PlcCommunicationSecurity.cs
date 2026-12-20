using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DataTrace.Domain.Entities;

namespace DataTrace.Plc.Security;

/// <summary>PLC TLS 选项：生产网络可选启用，默认不改变既有明文连接行为。</summary>
public sealed record PlcTlsOptions(bool Enabled = false, bool AllowUntrustedCertificate = false, string? ServerName = null);

/// <summary>通讯安全策略：PLC IP/端口白名单、连接来源限制、可选 TLS 与凭据外置。</summary>
public sealed record PlcCommunicationSecurityPolicy(
    IReadOnlyList<string>? AllowedPlcAddresses = null,
    IReadOnlyList<int>? AllowedPorts = null,
    IReadOnlyList<string>? AllowedSourceNetworks = null,
    bool RequireTls = false,
    bool AllowPlaintextFallback = true,
    bool ExternalizeCredentials = false,
    bool EncryptCredentialsAtRest = true)
{
    public static PlcCommunicationSecurityPolicy Permissive { get; } = new();

    public static PlcCommunicationSecurityPolicy Strict(
        IEnumerable<string> allowedAddresses,
        IEnumerable<int> allowedPorts,
        IEnumerable<string>? allowedSources = null)
        => new(
            AllowedPlcAddresses: allowedAddresses.ToList(),
            AllowedPorts: allowedPorts.ToList(),
            AllowedSourceNetworks: allowedSources?.ToList(),
            RequireTls: true,
            AllowPlaintextFallback: false,
            ExternalizeCredentials: true);
}

public sealed record PlcSecurityValidationResult(bool IsAllowed, IReadOnlyList<string> Violations)
{
    public string? FirstViolation => Violations.Count == 0 ? null : Violations[0];
}

/// <summary>PLC 通讯安全校验：连接前检查 IP/端口白名单、来源网络与 TLS 要求。</summary>
public static class PlcConnectionSecurityValidator
{
    public static PlcSecurityValidationResult Validate(
        PlcConnection connection,
        PlcCommunicationSecurityPolicy? policy = null,
        string? clientSourceAddress = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        policy ??= PlcCommunicationSecurityPolicy.Permissive;
        var violations = new List<string>();

        if (!IPAddress.TryParse(connection.Host, out var plcIp) && !string.Equals(connection.Host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            violations.Add($"PLC 地址「{MaskHost(connection.Host)}」不是合法 IP");
        }

        if (policy.AllowedPlcAddresses is { Count: > 0 })
        {
            if (!policy.AllowedPlcAddresses.Any(cidr => MatchesCidr(connection.Host, cidr)))
            {
                violations.Add($"PLC IP {MaskHost(connection.Host)} 不在白名单内");
            }
        }

        if (policy.AllowedPorts is { Count: > 0 } && !policy.AllowedPorts.Contains(connection.Port))
        {
            violations.Add($"PLC 端口 {connection.Port} 不在端口白名单内");
        }

        if (policy.AllowedPorts is null || policy.AllowedPorts.Count == 0)
        {
            if (connection.Port is <= 0 or > 65535)
            {
                violations.Add($"PLC 端口 {connection.Port} 超出合法范围");
            }
        }

        if (policy.AllowedSourceNetworks is { Count: > 0 })
        {
            if (string.IsNullOrWhiteSpace(clientSourceAddress))
            {
                violations.Add("已配置连接来源限制，但未提供客户端来源地址");
            }
            else if (!policy.AllowedSourceNetworks.Any(cidr => MatchesCidr(clientSourceAddress, cidr)))
            {
                violations.Add($"客户端来源地址 {MaskHost(clientSourceAddress)} 不在允许的网络内");
            }
        }

        if (policy.RequireTls)
        {
            var tls = PlcTlsOptionsReader.Read(connection);
            if (!tls.Enabled && !policy.AllowPlaintextFallback)
            {
                violations.Add("策略要求 TLS，但该 PLC 连接未启用 TLS");
            }
        }

        if (policy.ExternalizeCredentials && ContainsInlineSecret(connection.Extra))
        {
            violations.Add("连接配置包含内联凭据；生产环境要求凭据外置并使用引用标识");
        }

        if (connection.TimeoutMs <= 0 && connection.Brand != Domain.Enums.PlcBrand.Simulator)
        {
            violations.Add("PLC 连接超时必须大于零");
        }

        return new PlcSecurityValidationResult(violations.Count == 0, violations);
    }

    public static bool MatchesCidr(string? address, string? cidr)
    {
        if (string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(cidr))
        {
            return false;
        }

        var host = address.Trim();
        var rule = cidr.Trim();
        if (string.Equals(host, rule, StringComparison.OrdinalIgnoreCase) || (host == "localhost" && rule == "127.0.0.1"))
        {
            return true;
        }

        var slash = rule.IndexOf('/');
        if (slash < 0)
        {
            return string.Equals(host, rule, StringComparison.OrdinalIgnoreCase);
        }

        if (!IPAddress.TryParse(host, out var hostIp) || !IPAddress.TryParse(rule[..slash], out var networkIp))
        {
            return false;
        }

        if (hostIp.AddressFamily != networkIp.AddressFamily)
        {
            return false;
        }

        if (!int.TryParse(rule[(slash + 1)..], out var prefix))
        {
            return false;
        }

        var hostBytes = hostIp.GetAddressBytes();
        var networkBytes = networkIp.GetAddressBytes();
        var bits = Math.Clamp(prefix, 0, hostBytes.Length * 8);
        for (var i = 0; i < bits; i++)
        {
            var byteIndex = i / 8;
            var mask = 1 << (7 - (i % 8));
            if ((hostBytes[byteIndex] & mask) != (networkBytes[byteIndex] & mask))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsInlineSecret(string? extra)
    {
        if (string.IsNullOrWhiteSpace(extra))
        {
            return false;
        }

        var lower = extra.ToLowerInvariant();
        return SecretMarkers.Any(marker => lower.Contains(marker, StringComparison.Ordinal));
    }

    private static readonly string[] SecretMarkers = ["password", "pwd", "secret", "token", "apikey", "api_key"];

    internal static string MaskHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return "(empty)";
        }

        var parts = host.Split('.');
        return parts.Length == 4 ? $"{parts[0]}.{parts[1]}.*.*" : host.Length <= 4 ? "***" : host[..2] + "***";
    }
}

/// <summary>从连接 Extra 读取 TLS 配置（约定 tls=true / useTls=true）。</summary>
public static class PlcTlsOptionsReader
{
    public static PlcTlsOptions Read(PlcConnection connection)
    {
        if (string.IsNullOrWhiteSpace(connection.Extra))
        {
            return new PlcTlsOptions();
        }

        try
        {
            using var doc = JsonDocument.Parse(connection.Extra);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new PlcTlsOptions();
            }

            var enabled = ReadBool(doc.RootElement, "tls") ?? ReadBool(doc.RootElement, "useTls") ?? false;
            var untrusted = ReadBool(doc.RootElement, "allowUntrustedCertificate") ?? false;
            var serverName = ReadString(doc.RootElement, "tlsServerName") ?? ReadString(doc.RootElement, "serverName");
            return new PlcTlsOptions(enabled, untrusted, serverName);
        }
        catch (JsonException)
        {
            return new PlcTlsOptions();
        }
    }

    private static bool? ReadBool(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return property.Value.GetBoolean();
            }
        }

        return null;
    }

    private static string? ReadString(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String)
            {
                return property.Value.GetString();
            }
        }

        return null;
    }
}

/// <summary>连接配置脱敏：提供给页面/日志的 PLC 连接不包含凭据原文。</summary>
public sealed record PlcMaskedConnection(
    string Name,
    string Host,
    int Port,
    bool HostMasked,
    string? ExtraMasked);

public static class PlcConnectionMasker
{
    private static readonly string[] SensitiveKeys = ["password", "pwd", "secret", "token", "apikey", "api_key", "credential", "connectionString"];

    /// <summary>脱敏连接显示：主机按策略掩码，Extra 中密码/令牌等字段被星号替换。</summary>
    public static PlcMaskedConnection Mask(PlcConnection connection, bool maskHost = false)
        => new(
            connection.Name,
            maskHost ? PlcConnectionSecurityValidator.MaskHost(connection.Host) : connection.Host,
            connection.Port,
            maskHost,
            MaskExtra(connection.Extra));

    public static string? MaskExtra(string? extra)
    {
        if (string.IsNullOrWhiteSpace(extra))
        {
            return extra;
        }

        try
        {
            using var doc = JsonDocument.Parse(extra);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return MaskPlainText(extra);
            }

            var builder = new StringBuilder("{");
            var first = true;
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (!first)
                {
                    builder.Append(',');
                }

                first = false;
                builder.Append('"').Append(property.Name).Append("\":");
                if (IsSensitive(property.Name))
                {
                    builder.Append("\"***\"");
                }
                else
                {
                    builder.Append(property.Value.GetRawText());
                }
            }

            return builder.Append('}').ToString();
        }
        catch (JsonException)
        {
            return MaskPlainText(extra);
        }
    }

    /// <summary>把日志消息里出现的连接凭据替换为 ***，防止密码写入日志。</summary>
    public static string RedactLog(string? message, PlcConnection connection)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return message ?? "";
        }

        var result = message;
        foreach (var secret in ExtractSecrets(connection))
        {
            if (!string.IsNullOrEmpty(secret))
            {
                result = result.Replace(secret, "***", StringComparison.Ordinal);
            }
        }

        return result;
    }

    public static IReadOnlyList<string> ExtractSecrets(PlcConnection connection)
    {
        var secrets = new List<string>();
        if (string.IsNullOrWhiteSpace(connection.Extra))
        {
            return secrets;
        }

        try
        {
            using var doc = JsonDocument.Parse(connection.Extra);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in doc.RootElement.EnumerateObject())
                {
                    if (IsSensitive(property.Name) && property.Value.ValueKind == JsonValueKind.String)
                    {
                        var value = property.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            secrets.Add(value);
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Extra 不是 JSON：按 key=value 形式提取敏感值。
            foreach (var part in connection.Extra.Split([';', ',', '&'], StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                if (eq > 0 && IsSensitive(part[..eq]))
                {
                    var value = part[(eq + 1)..].Trim();
                    if (value.Length > 0)
                    {
                        secrets.Add(value);
                    }
                }
            }
        }

        return secrets;
    }

    private static bool IsSensitive(string key)
        => SensitiveKeys.Any(marker => key.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private static string MaskPlainText(string text)
        => "***";
}

/// <summary>凭据加密保护：AES-GCM 加解密，密文格式为 base64(nonce|tag|ciphertext)，异常消息不含明文。</summary>
public sealed class PlcCredentialProtector
{
    private readonly byte[] _key;

    public PlcCredentialProtector(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length is not (16 or 24 or 32))
        {
            throw new ArgumentException("AES 密钥长度必须为 16/24/32 字节", nameof(key));
        }

        _key = key.ToArray();
    }

    /// <summary>从配置的外部凭据经派生的密钥构造；主密钥本身不得出现在日志中。</summary>
    public static PlcCredentialProtector FromMasterSecret(string masterSecret)
    {
        if (string.IsNullOrWhiteSpace(masterSecret))
        {
            throw new ArgumentException("主密钥不能为空", nameof(masterSecret));
        }

        var derived = SHA256.HashData(Encoding.UTF8.GetBytes(masterSecret));
        return new PlcCredentialProtector(derived);
    }

    public string Protect(string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var cipher = new byte[plainBytes.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(nonce, plainBytes, cipher, tag);
        var output = new byte[nonce.Length + tag.Length + cipher.Length];
        Buffer.BlockCopy(nonce, 0, output, 0, nonce.Length);
        Buffer.BlockCopy(tag, 0, output, nonce.Length, tag.Length);
        Buffer.BlockCopy(cipher, 0, output, nonce.Length + tag.Length, cipher.Length);
        return Convert.ToBase64String(output);
    }

    public bool TryUnprotect(string? protectedValue, out string? plaintext)
    {
        plaintext = null;
        if (string.IsNullOrWhiteSpace(protectedValue))
        {
            return false;
        }

        try
        {
            var data = Convert.FromBase64String(protectedValue);
            if (data.Length < 28)
            {
                return false;
            }

            var nonce = data.AsSpan(0, 12);
            var tag = data.AsSpan(12, 16);
            var cipher = data.AsSpan(28);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(_key, 16);
            aes.Decrypt(nonce, cipher, tag, plain);
            plaintext = Encoding.UTF8.GetString(plain);
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return false;
        }
    }

    public string Unprotect(string? protectedValue)
        => TryUnprotect(protectedValue, out var plaintext)
            ? plaintext ?? ""
            : throw new CryptographicException("凭据解密失败：密文无效或密钥不匹配");
}
