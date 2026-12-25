using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DataTrace.Application.Backup;
using DataTrace.Application.Configuration;
using Microsoft.Extensions.Logging;

namespace DataTrace.Infrastructure.Backup;

internal static class BackupSigningKeyResolver
{
    public static BackupSigningKeyInfo? ResolveCurrent(BackupOptions options, ILogger? logger = null)
    {
        var keyFile = !string.IsNullOrWhiteSpace(options.SigningKeyPath)
            ? options.SigningKeyPath.Trim()
            : options.EncryptionKeyRingPath?.Trim() ?? "";

        if (!string.IsNullOrWhiteSpace(keyFile))
        {
            if (File.Exists(keyFile))
            {
                try
                {
                    var ring = BackupKeyRing.LoadFromFile(keyFile);
                    return new BackupSigningKeyInfo(ring.GetKey(ring.CurrentVersion), ring.CurrentVersion, "key-ring");
                }
                catch (Exception ex) when (ex is BackupEncryptionException or JsonException)
                {
                    var raw = File.ReadAllText(keyFile).Trim();
                    if (!string.IsNullOrEmpty(raw))
                    {
                        return new BackupSigningKeyInfo(DecodeOrHashKey(raw), 1, "key-file");
                    }

                    logger?.LogWarning(ex, "读取备份签名密钥文件失败：{Path}", keyFile);
                }
            }
            else
            {
                logger?.LogWarning("配置的备份签名密钥文件不存在：{Path}", keyFile);
            }
        }

        var envName = string.IsNullOrWhiteSpace(options.SigningKeyEnvVar)
            ? "DATATRACE_BACKUP_SIGNING_KEY"
            : options.SigningKeyEnvVar.Trim();
        var envValue = Environment.GetEnvironmentVariable(envName);
        if (!string.IsNullOrWhiteSpace(envValue))
        {
            var trimmed = envValue.Trim();
            if (trimmed.StartsWith('{'))
            {
                try
                {
                    var ring = BackupKeyRing.LoadFromEnvironment(envName);
                    return new BackupSigningKeyInfo(ring.GetKey(ring.CurrentVersion), ring.CurrentVersion, "environment-ring");
                }
                catch (Exception ex) when (ex is BackupEncryptionException or JsonException)
                {
                    logger?.LogWarning(ex, "解析环境变量 {Env} 中的密钥环失败，按原始密钥处理", envName);
                }
            }

            return new BackupSigningKeyInfo(DecodeOrHashKey(trimmed), 1, "environment");
        }

        return null;
    }

    public static BackupSigningKeyInfo? ResolveForVersion(BackupOptions options, int keyVersion, ILogger? logger = null)
    {
        var keyFile = !string.IsNullOrWhiteSpace(options.SigningKeyPath)
            ? options.SigningKeyPath.Trim()
            : options.EncryptionKeyRingPath?.Trim() ?? "";

        if (!string.IsNullOrWhiteSpace(keyFile) && File.Exists(keyFile))
        {
            try
            {
                var ring = BackupKeyRing.LoadFromFile(keyFile);
                if (ring.HasKey(keyVersion))
                {
                    return new BackupSigningKeyInfo(ring.GetKey(keyVersion), keyVersion, "key-ring");
                }
            }
            catch (Exception ex) when (ex is BackupEncryptionException or JsonException)
            {
                var raw = File.ReadAllText(keyFile).Trim();
                if (!string.IsNullOrEmpty(raw) && keyVersion == 1)
                {
                    return new BackupSigningKeyInfo(DecodeOrHashKey(raw), 1, "key-file");
                }

                logger?.LogWarning(ex, "读取备份签名密钥文件失败：{Path}", keyFile);
            }
        }

        var envName = string.IsNullOrWhiteSpace(options.SigningKeyEnvVar)
            ? "DATATRACE_BACKUP_SIGNING_KEY"
            : options.SigningKeyEnvVar.Trim();
        var envValue = Environment.GetEnvironmentVariable(envName);
        if (!string.IsNullOrWhiteSpace(envValue))
        {
            var trimmed = envValue.Trim();
            if (trimmed.StartsWith('{'))
            {
                try
                {
                    var ring = BackupKeyRing.LoadFromEnvironment(envName);
                    if (ring.HasKey(keyVersion))
                    {
                        return new BackupSigningKeyInfo(ring.GetKey(keyVersion), keyVersion, "environment-ring");
                    }
                }
                catch (Exception ex) when (ex is BackupEncryptionException or JsonException)
                {
                    logger?.LogWarning(ex, "解析环境变量 {Env} 中的密钥环失败", envName);
                }
            }
            else if (keyVersion == 1)
            {
                return new BackupSigningKeyInfo(DecodeOrHashKey(trimmed), 1, "environment");
            }
        }

        return null;
    }

    private static byte[] DecodeOrHashKey(string raw)
    {
        // 统一支持 64 位 hex、base64 或任意口令（通过 SHA256 派生 32 字节密钥）
        if (raw.Length == 64 && raw.All(Uri.IsHexDigit))
        {
            return Convert.FromHexString(raw);
        }

        try
        {
            var decoded = Convert.FromBase64String(raw);
            if (decoded.Length >= 16)
            {
                return decoded;
            }
        }
        catch (FormatException)
        {
        }

        return SHA256.HashData(Encoding.UTF8.GetBytes(raw));
    }
}
