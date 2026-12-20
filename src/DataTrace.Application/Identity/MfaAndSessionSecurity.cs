using System.Security.Cryptography;
using System.Text;

namespace DataTrace.Application.Identity;

public enum MfaMethod
{
    Totp = 0,
    WebAuthn = 1,
    RecoveryCode = 2
}

/// <summary>已登记的多因素认证凭据；不保存 TOTP 明文密钥之外的任何敏感值。</summary>
public sealed record MfaFactor(
    string UserName,
    MfaMethod Method,
    string Name,
    string CredentialId,
    string? SecretProtected,
    bool Enabled,
    DateTime EnrolledAt,
    DateTime? LastUsedAt,
    long SignatureCounter = 0);

/// <summary>MFA 安全策略：管理员强制 MFA、高风险操作二次确认。</summary>
public sealed record MfaSecurityPolicy(
    bool EnforceForAdministrators = true,
    bool EnforceForEngineers = false,
    bool HighRiskOperationsRequireMfa = true,
    bool HighRiskOperationsRequireSecondConfirmation = true,
    int TotpWindowSteps = 1,
    int TotpStepSeconds = 30,
    TimeSpan? MaxWebAuthnChallengeAge = null)
{
    public static MfaSecurityPolicy Default { get; } = new();

    public bool RequiresMfa(IReadOnlyCollection<string> roles)
    {
        if (EnforceForAdministrators && roles.Any(r => string.Equals(r, "Administrator", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return EnforceForEngineers && roles.Any(r => string.Equals(r, "Engineer", StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>高风险操作清单：发布配置、恢复备份、管理用户、撤销 MCP 令牌等。</summary>
public static class HighRiskOperations
{
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "config.publish",
        "config.rollback",
        "backup.restore",
        "user.manage",
        "mcp.token.create",
        "mcp.token.revoke",
        "security.session.revoke",
        "alarm.suppress"
    };

    public static bool IsHighRisk(string operation) => All.Contains(operation);

    public static bool RequiresSecondConfirmation(string operation, MfaSecurityPolicy? policy = null)
    {
        policy ??= MfaSecurityPolicy.Default;
        return IsHighRisk(operation) && policy.HighRiskOperationsRequireSecondConfirmation;
    }

    public static bool RequiresMfa(string operation, MfaSecurityPolicy? policy = null)
    {
        policy ??= MfaSecurityPolicy.Default;
        return IsHighRisk(operation) && policy.HighRiskOperationsRequireMfa;
    }
}

/// <summary>RFC 6238 TOTP 生成与校验（SHA-1，默认 30 秒步长、6 位码）。</summary>
public static class TotpAuthenticator
{
    public static string GenerateSecret(int bytes = 20)
    {
        var data = RandomNumberGenerator.GetBytes(Math.Max(10, bytes));
        return Base32Encode(data);
    }

    public static string ComputeCode(string base32Secret, DateTime utcTime, int stepSeconds = 30, int digits = 6)
    {
        var key = Base32Decode(base32Secret);
        var counter = (long)(utcTime.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds / Math.Max(1, stepSeconds);
        var counterBytes = BitConverter.GetBytes(counter);
        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(counterBytes);
        }

        using var hmac = new HMACSHA1(key);
        var hash = hmac.ComputeHash(counterBytes);
        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24)
                     | (hash[offset + 1] << 16)
                     | (hash[offset + 2] << 8)
                     | hash[offset + 3];
        var code = binary % (int)Math.Pow(10, digits);
        return code.ToString($"D{digits}");
    }

    public static bool Verify(string base32Secret, string? code, DateTime utcTime, int windowSteps = 1, int stepSeconds = 30)
    {
        if (string.IsNullOrWhiteSpace(base32Secret) || string.IsNullOrWhiteSpace(code))
        {
            return false;
        }

        var trimmed = code.Trim();
        for (var step = -windowSteps; step <= windowSteps; step++)
        {
            var probe = utcTime.AddSeconds(step * stepSeconds);
            var expected = ComputeCode(base32Secret, probe, stepSeconds);
            if (CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(expected),
                    Encoding.UTF8.GetBytes(trimmed)))
            {
                return true;
            }
        }

        return false;
    }

    private static string Base32Encode(byte[] data)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var builder = new StringBuilder((data.Length * 8 + 4) / 5);
        var buffer = 0;
        var bitsLeft = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bitsLeft += 8;
            while (bitsLeft >= 5)
            {
                builder.Append(alphabet[(buffer >> (bitsLeft - 5)) & 31]);
                bitsLeft -= 5;
            }
        }

        if (bitsLeft > 0)
        {
            builder.Append(alphabet[(buffer << (5 - bitsLeft)) & 31]);
        }

        return builder.ToString();
    }

    private static byte[] Base32Decode(string text)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var normalized = text.Trim().Replace("=", "").Replace(" ", "").ToUpperInvariant();
        var bytes = new List<byte>(normalized.Length * 5 / 8);
        var buffer = 0;
        var bitsLeft = 0;
        foreach (var c in normalized)
        {
            var index = alphabet.IndexOf(c);
            if (index < 0)
            {
                throw new FormatException("TOTP 密钥格式无效");
            }

            buffer = (buffer << 5) | index;
            bitsLeft += 5;
            if (bitsLeft >= 8)
            {
                bytes.Add((byte)((buffer >> (bitsLeft - 8)) & 0xFF));
                bitsLeft -= 8;
            }
        }

        return bytes.ToArray();
    }
}

public sealed record WebAuthnChallenge(string ChallengeId, string UserName, string Challenge, DateTime ExpiresAt, string? RiskyOperation);

public sealed record WebAuthnRegistration(string UserName, string CredentialId, byte[] PublicKey, long SignatureCounter, string? Aaguid, DateTime RegisteredAt);

/// <summary>多因素认证契约：TOTP 登记/校验、WebAuthn 登记/认证。具体存储由 Identity 层实现。</summary>
public interface IMfaService
{
    Task<string> BeginTotpEnrollmentAsync(string userName, CancellationToken cancellationToken = default);
    Task<bool> ConfirmTotpEnrollmentAsync(string userName, string code, CancellationToken cancellationToken = default);
    Task<bool> VerifyTotpAsync(string userName, string code, DateTime utcNow, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MfaFactor>> ListFactorsAsync(string userName, CancellationToken cancellationToken = default);
    Task<WebAuthnChallenge> CreateWebAuthnChallengeAsync(string userName, string? riskyOperation = null, CancellationToken cancellationToken = default);
    Task<bool> CompleteWebAuthnRegistrationAsync(WebAuthnRegistration registration, CancellationToken cancellationToken = default);
    Task<bool> VerifyWebAuthnAssertionAsync(string userName, string challengeId, string credentialId, byte[] signature, uint authenticatorData, CancellationToken cancellationToken = default);
    Task<bool> RemoveFactorAsync(string userName, string credentialId, string actor, CancellationToken cancellationToken = default);
}

/// <summary>登录会话视图：全部会话列表、主动撤销、管理员强制下线。</summary>
public sealed record UserSessionInfo(
    string SessionId,
    string UserName,
    string SourceIp,
    string UserAgent,
    DateTime CreatedAtUtc,
    DateTime LastSeenAtUtc,
    DateTime? RevokedAtUtc,
    bool IsCurrent = false,
    string? RevokedBy = null)
{
    public bool IsActive(DateTime utcNow) => RevokedAtUtc is null && utcNow - LastSeenAtUtc < TimeSpan.FromDays(7);
}

public interface IUserSessionStore
{
    Task<IReadOnlyList<UserSessionInfo>> ListAsync(string? userName = null, CancellationToken cancellationToken = default);
    Task RegisterAsync(UserSessionInfo session, CancellationToken cancellationToken = default);
    Task TouchAsync(string sessionId, DateTime utcNow, CancellationToken cancellationToken = default);
    Task<bool> RevokeAsync(string sessionId, string actor, string reason, CancellationToken cancellationToken = default);
    Task<int> RevokeAllAsync(string userName, string actor, string reason, CancellationToken cancellationToken = default);
}

/// <summary>内存会话登记表：供测试与无数据库场景使用，接口语义与生产存储一致。</summary>
public sealed class InMemoryUserSessionStore : IUserSessionStore
{
    private readonly List<UserSessionInfo> _sessions = [];
    private readonly List<(DateTime AtUtc, string Actor, string Action, string Target, string Reason)> _audit = [];
    private readonly object _gate = new();

    public async Task<IReadOnlyList<UserSessionInfo>> ListAsync(string? userName = null, CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask;
        lock (_gate)
        {
            return _sessions
                .Where(s => string.IsNullOrWhiteSpace(userName) || string.Equals(s.UserName, userName.Trim(), StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(s => s.LastSeenAtUtc)
                .ToList();
        }
    }

    public Task RegisterAsync(UserSessionInfo session, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _sessions.RemoveAll(s => s.SessionId == session.SessionId);
            _sessions.Add(session);
        }

        return Task.CompletedTask;
    }

    public Task TouchAsync(string sessionId, DateTime utcNow, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var index = _sessions.FindIndex(s => s.SessionId == sessionId);
            if (index >= 0)
            {
                _sessions[index] = _sessions[index] with { LastSeenAtUtc = utcNow };
            }
        }

        return Task.CompletedTask;
    }

    public Task<bool> RevokeAsync(string sessionId, string actor, string reason, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var index = _sessions.FindIndex(s => s.SessionId == sessionId);
            if (index < 0 || _sessions[index].RevokedAtUtc is not null)
            {
                return Task.FromResult(false);
            }

            _sessions[index] = _sessions[index] with
            {
                RevokedAtUtc = DateTime.UtcNow,
                RevokedBy = actor
            };
            _audit.Add((DateTime.UtcNow, actor, "session.revoke", sessionId, reason));
            return Task.FromResult(true);
        }
    }

    public Task<int> RevokeAllAsync(string userName, string actor, string reason, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var count = 0;
            for (var i = 0; i < _sessions.Count; i++)
            {
                if (string.Equals(_sessions[i].UserName, userName, StringComparison.OrdinalIgnoreCase)
                    && _sessions[i].RevokedAtUtc is null)
                {
                    _sessions[i] = _sessions[i] with { RevokedAtUtc = DateTime.UtcNow, RevokedBy = actor };
                    count++;
                }
            }

            if (count > 0)
            {
                _audit.Add((DateTime.UtcNow, actor, "session.revoke-all", userName, reason));
            }

            return Task.FromResult(count);
        }
    }

    public IReadOnlyList<(DateTime AtUtc, string Actor, string Action, string Target, string Reason)> AuditLog
    {
        get { lock (_gate) { return _audit.ToList(); } }
    }
}

/// <summary>密码泄露检测契约：实现可用 HIBP k-匿名范围查询或组织内部泄露库。</summary>
public interface IPasswordBreachChecker
{
    Task<bool> IsBreachedAsync(string password, CancellationToken cancellationToken = default);
}

/// <summary>登录失败告警：超过阈值的连续失败生成安全事件，供通知管理员。</summary>
public sealed record LoginFailureAlert(
    string UserName,
    string SourceIp,
    int FailureCount,
    DateTime WindowStartUtc,
    DateTime WindowEndUtc,
    string Message,
    DateTime TriggeredAtUtc);

public interface ILoginFailureMonitor
{
    Task<LoginFailureAlert?> ReportFailureAsync(string userName, string sourceIp, DateTime utcNow, CancellationToken cancellationToken = default);
    Task ResetAsync(string userName, CancellationToken cancellationToken = default);
}

/// <summary>登录失败告警内存实现：可配置窗口与阈值，达到阈值时只告警一次。</summary>
public sealed class InMemoryLoginFailureMonitor(
    int threshold = 5,
    TimeSpan? window = null) : ILoginFailureMonitor
{
    private readonly TimeSpan _window = window is { } w && w > TimeSpan.Zero ? w : TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, (int Count, DateTime WindowStart, DateTime LastAt, bool Alerted)> _state = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public Task<LoginFailureAlert?> ReportFailureAsync(string userName, string sourceIp, DateTime utcNow, CancellationToken cancellationToken = default)
    {
        var key = $"{userName}|{sourceIp}";
        lock (_gate)
        {
            _state.TryGetValue(key, out var current);
            if (current.Count == 0 || utcNow - current.WindowStart > _window)
            {
                current = (0, utcNow, utcNow, false);
            }

            var count = current.Count + 1;
            var alerted = current.Alerted;
            if (count >= Math.Max(1, threshold) && !alerted)
            {
                alerted = true;
                _state[key] = (count, current.WindowStart, utcNow, alerted);
                return Task.FromResult<LoginFailureAlert?>(new LoginFailureAlert(
                    userName,
                    sourceIp,
                    count,
                    current.WindowStart,
                    utcNow,
                    $"账号 {userName} 在 {(utcNow - current.WindowStart).TotalMinutes:0.#} 分钟内登录失败 {count} 次（来源 {sourceIp}）",
                    utcNow));
            }

            _state[key] = (count, current.WindowStart, utcNow, alerted);
            return Task.FromResult<LoginFailureAlert?>(null);
        }
    }

    public Task ResetAsync(string userName, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            foreach (var key in _state.Keys.Where(k => k.StartsWith(userName + "|", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                _state.Remove(key);
            }
        }

        return Task.CompletedTask;
    }
}
