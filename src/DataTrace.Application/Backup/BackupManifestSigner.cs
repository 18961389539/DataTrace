using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace DataTrace.Application.Backup;

public sealed record BackupSigningKeyInfo(byte[] Key, int Version, string Source);

public sealed record ManifestVerificationResult(bool Valid, string Algorithm, string Detail);

/// <summary>
/// 备份清单规范化签名与验签：
/// 对清单核心元数据与文件列表生成跨平台（C# / PowerShell 一致）的规范化文本，
/// 配置密钥时使用 HMAC-SHA256，未配置密钥时降级为 sha256-digest 完整性摘要。
/// </summary>
public static class BackupManifestSigner
{
    public const string HmacSha256Algorithm = "hmac-sha256";
    public const string Sha256DigestAlgorithm = "sha256-digest";

    public static string BuildCanonicalString(BackupManifestDocument manifest)
    {
        var sb = new StringBuilder();
        sb.Append("formatVersion=").Append(manifest.FormatVersion.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("backupType=").Append(manifest.BackupType ?? "").Append('\n');
        sb.Append("complete=").Append(manifest.Complete ? "true" : "false").Append('\n');
        sb.Append("appVersion=").Append(manifest.AppVersion ?? "").Append('\n');
        sb.Append("softwareVersion=").Append(manifest.SoftwareVersion ?? "").Append('\n');
        sb.Append("buildCommit=").Append(manifest.BuildCommit ?? "").Append('\n');
        sb.Append("configVersion=").Append(manifest.ConfigVersion.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("configSchemaVersion=").Append(manifest.ConfigSchemaVersion ?? "").Append('\n');
        sb.Append("backupTaskId=").Append(manifest.BackupTaskId ?? "").Append('\n');
        sb.Append("generatedAt=").Append(manifest.GeneratedAt ?? "").Append('\n');
        sb.Append("createdAt=").Append(manifest.CreatedAt ?? "").Append('\n');
        sb.Append("finishedAt=").Append(manifest.FinishedAt ?? "").Append('\n');
        sb.Append("dataRoot=").Append(manifest.DataRoot ?? "").Append('\n');
        sb.Append("roots=").Append(string.Join(",", (manifest.Roots ?? []).OrderBy(x => x, StringComparer.Ordinal))).Append('\n');
        sb.Append("databaseMonths=").Append(string.Join(",", (manifest.DatabaseMonths ?? []).OrderBy(x => x, StringComparer.Ordinal))).Append('\n');
        sb.Append("spoolIncluded=").Append(manifest.SpoolIncluded ? "true" : "false").Append('\n');
        sb.Append("spoolFileCount=").Append(manifest.SpoolFileCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("spoolBytes=").Append(manifest.SpoolBytes.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("mesOutboxIncluded=").Append(manifest.MesOutboxIncluded ? "true" : "false").Append('\n');
        sb.Append("mesOutboxTotalCount=").Append(manifest.MesOutboxTotalCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("curveReferenceCount=").Append(manifest.CurveReferenceCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("archiveReferenceCount=").Append(manifest.ArchiveReferenceCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("referenceIntegrityOk=").Append(manifest.ReferenceIntegrityOk ? "true" : "false").Append('\n');

        foreach (var file in (manifest.Files ?? []).OrderBy(f => f.File ?? "", StringComparer.Ordinal))
        {
            sb.Append("file:")
              .Append(file.File ?? "").Append('|')
              .Append(file.Kind ?? "").Append('|')
              .Append(file.SizeBytes.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append((file.Sha256 ?? "").ToLowerInvariant()).Append('|')
              .Append(file.Integrity ?? "").Append('|')
              .Append(file.DatabaseMonth ?? "").Append('\n');
        }

        return sb.ToString();
    }

    public static BackupManifestSignature Sign(
        BackupManifestDocument manifest,
        BackupSigningKeyInfo? keyInfo,
        DateTimeOffset? signedAt = null)
    {
        var canonical = Encoding.UTF8.GetBytes(BuildCanonicalString(manifest));
        var canonicalSha = Convert.ToHexString(SHA256.HashData(canonical)).ToLowerInvariant();
        var timestamp = (signedAt ?? DateTimeOffset.Now).ToString("o");

        if (keyInfo is not null && keyInfo.Key.Length > 0)
        {
            var hmac = Convert.ToHexString(HMACSHA256.HashData(keyInfo.Key, canonical)).ToLowerInvariant();
            return new BackupManifestSignature
            {
                Algorithm = HmacSha256Algorithm,
                KeyVersion = keyInfo.Version,
                KeySource = keyInfo.Source,
                CanonicalSha256 = canonicalSha,
                Signature = hmac,
                SignedAt = timestamp
            };
        }

        return new BackupManifestSignature
        {
            Algorithm = Sha256DigestAlgorithm,
            KeyVersion = 0,
            KeySource = "none",
            CanonicalSha256 = canonicalSha,
            Signature = canonicalSha,
            SignedAt = timestamp
        };
    }

    public static ManifestVerificationResult Verify(
        BackupManifestDocument manifest,
        Func<int, BackupSigningKeyInfo?>? resolveKey = null)
    {
        var sig = manifest.Signature;
        if (sig is null || string.IsNullOrWhiteSpace(sig.Signature) || string.IsNullOrWhiteSpace(sig.CanonicalSha256))
        {
            return new ManifestVerificationResult(false, "missing", "备份清单缺少防篡改签名");
        }

        var canonical = Encoding.UTF8.GetBytes(BuildCanonicalString(manifest));
        var actualSha = Convert.ToHexString(SHA256.HashData(canonical)).ToLowerInvariant();
        if (!FixedTimeHexEquals(actualSha, sig.CanonicalSha256))
        {
            return new ManifestVerificationResult(false, sig.Algorithm, "备份清单内容与规范化摘要不匹配，manifest.json 可能已被篡改");
        }

        if (string.Equals(sig.Algorithm, HmacSha256Algorithm, StringComparison.OrdinalIgnoreCase))
        {
            var keyInfo = resolveKey?.Invoke(sig.KeyVersion);
            if (keyInfo is null || keyInfo.Key.Length == 0)
            {
                return new ManifestVerificationResult(false, sig.Algorithm, $"缺少清单签名密钥（keyVersion={sig.KeyVersion}），无法验证 HMAC-SHA256 签名");
            }

            var expectedHmac = Convert.ToHexString(HMACSHA256.HashData(keyInfo.Key, canonical)).ToLowerInvariant();
            if (!FixedTimeHexEquals(expectedHmac, sig.Signature))
            {
                return new ManifestVerificationResult(false, sig.Algorithm, "备份清单 HMAC-SHA256 签名校验失败，清单可能已被篡改");
            }

            return new ManifestVerificationResult(true, sig.Algorithm, $"HMAC-SHA256 签名校验通过（keyVersion={sig.KeyVersion}）");
        }

        if (string.Equals(sig.Algorithm, Sha256DigestAlgorithm, StringComparison.OrdinalIgnoreCase))
        {
            if (!FixedTimeHexEquals(actualSha, sig.Signature))
            {
                return new ManifestVerificationResult(false, sig.Algorithm, "备份清单完整性摘要校验失败");
            }

            return new ManifestVerificationResult(true, sig.Algorithm, "完整性摘要校验通过（未配置 HMAC 签名密钥，降级模式）");
        }

        return new ManifestVerificationResult(false, sig.Algorithm ?? "unknown", $"不支持的清单签名算法：{sig.Algorithm}");
    }

    private static bool FixedTimeHexEquals(string leftHex, string rightHex)
    {
        var leftBytes = Encoding.UTF8.GetBytes(leftHex.Trim().ToLowerInvariant());
        var rightBytes = Encoding.UTF8.GetBytes(rightHex.Trim().ToLowerInvariant());
        return leftBytes.Length == rightBytes.Length
            && CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }
}
