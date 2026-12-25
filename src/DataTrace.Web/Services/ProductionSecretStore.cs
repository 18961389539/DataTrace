using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using DataTrace.Security;
using Microsoft.AspNetCore.DataProtection;

namespace DataTrace.Web.Services;

/// <summary>
/// 生产密钥保护存储：
/// - Windows：使用本机 DPAPI（或 DataProtection DPAPI 密钥环）加密落盘（dpapi:...）；
/// - Linux：使用 DataProtection 密钥环 + 受限权限目录（0700）/文件（0600）保护，并支持环境变量与 /run/secrets；
/// - 加载明文后自动登记到 SecretRedactor，防止写入普通日志或支持包。
/// </summary>
public sealed class ProductionSecretStore
{
    public const string ProtectedPrefix = "dp:";
    private const string LegacyDpapiPrefix = "dpapi:";
    private readonly IDataProtector _protector;
    private readonly string _secretsDirectory;

    public ProductionSecretStore(string dataRoot, IDataProtectionProvider? provider = null)
    {
        var keyRingDir = ResolveKeyRingDirectory(dataRoot);
        _secretsDirectory = Path.Combine(dataRoot, "secrets");
        EnsureRestrictedDirectory(keyRingDir);
        EnsureRestrictedDirectory(_secretsDirectory);

        provider ??= CreatePlatformDataProtectionProvider(keyRingDir);
        _protector = provider.CreateProtector("DataTrace.ProductionSecrets.v1");
    }

    public static string ResolveKeyRingDirectory(string dataRoot)
        => Path.Combine(dataRoot, "keys");

    public static IDataProtectionProvider CreatePlatformDataProtectionProvider(string keyRingDirectory)
    {
        EnsureRestrictedDirectory(keyRingDirectory);
        return DataProtectionProvider.Create(new DirectoryInfo(keyRingDirectory), cfg =>
        {
            cfg.SetApplicationName("DataTrace");
            if (OperatingSystem.IsWindows())
            {
                ProtectWithWindowsDpapi(cfg);
            }
        });
    }

    [SupportedOSPlatform("windows")]
    private static void ProtectWithWindowsDpapi(IDataProtectionBuilder builder)
        => builder.ProtectKeysWithDpapi(protectToLocalMachine: true);

    public string Protect(string? plaintext)
    {
        if (string.IsNullOrWhiteSpace(plaintext))
        {
            return "";
        }

        var trimmed = plaintext.Trim();
        SecretRedactor.RegisterRuntimeSecret(trimmed);

        if (trimmed.StartsWith(ProtectedPrefix, StringComparison.Ordinal)
            || trimmed.StartsWith(LegacyDpapiPrefix, StringComparison.Ordinal))
        {
            return trimmed;
        }

        if (OperatingSystem.IsWindows())
        {
            var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(trimmed), null, DataProtectionScope.LocalMachine);
            return LegacyDpapiPrefix + Convert.ToBase64String(bytes);
        }

        return ProtectedPrefix + _protector.Protect(trimmed);
    }

    public string? Unprotect(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
        {
            return null;
        }

        var trimmed = stored.Trim();
        string? plaintext = null;
        if (trimmed.StartsWith(LegacyDpapiPrefix, StringComparison.Ordinal))
        {
            if (OperatingSystem.IsWindows())
            {
                var cipher = Convert.FromBase64String(trimmed[LegacyDpapiPrefix.Length..]);
                plaintext = Encoding.UTF8.GetString(ProtectedData.Unprotect(cipher, null, DataProtectionScope.LocalMachine));
            }
        }
        else if (trimmed.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
        {
            plaintext = _protector.Unprotect(trimmed[ProtectedPrefix.Length..]);
        }
        else
        {
            plaintext = trimmed;
        }

        if (!string.IsNullOrWhiteSpace(plaintext))
        {
            SecretRedactor.RegisterRuntimeSecret(plaintext);
        }

        return plaintext;
    }

    /// <summary>按平台从环境变量、Linux /run/secrets 或受限文件读取外部密钥（避免写入 appsettings）。</summary>
    public string? ReadExternalSecret(string envVarName, string? secretFileName = null)
    {
        var envVal = Environment.GetEnvironmentVariable(envVarName);
        if (!string.IsNullOrWhiteSpace(envVal))
        {
            var trimmed = envVal.Trim();
            SecretRedactor.RegisterRuntimeSecret(trimmed);
            return trimmed;
        }

        if (!string.IsNullOrWhiteSpace(secretFileName))
        {
            var candidates = new List<string> { Path.Combine(_secretsDirectory, secretFileName) };
            if (OperatingSystem.IsLinux())
            {
                candidates.Add(Path.Combine("/run/secrets", secretFileName));
            }

            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    var content = Unprotect(File.ReadAllText(candidate));
                    if (!string.IsNullOrWhiteSpace(content))
                    {
                        return content;
                    }
                }
            }
        }

        return null;
    }

    public static void EnsureRestrictedDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (OperatingSystem.IsLinux())
        {
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch
            {
            }
        }
    }

    public static void EnsureRestrictedFile(string path)
    {
        if (OperatingSystem.IsLinux() && File.Exists(path))
        {
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
            }
        }
    }
}
