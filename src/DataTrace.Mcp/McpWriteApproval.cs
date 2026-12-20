using System.Collections.Concurrent;
using DataTrace.Domain.Constants;
using ModelContextProtocol;

namespace DataTrace.Mcp;

/// <summary>写操作审批级别：只读 / 模拟执行 / 需要确认 / 需要管理员批准 / 禁止远程执行。</summary>
public enum McpWriteApprovalLevel
{
    ReadOnly = 0,
    Simulate = 1,
    RequiresConfirmation = 2,
    RequiresAdminApproval = 3,
    ForbiddenRemote = 4
}

public sealed record McpWritePreviewTicket(
    string OperationId,
    string Tool,
    string UserName,
    string Fingerprint,
    object Impact,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt);

public sealed class McpWriteApprovalPolicy
{
    public const string AdministratorApprovalHint = "该操作需要管理员批准（Administrator 角色）并传 confirm=true。";

    public static McpWriteApprovalLevel Classify(string operation, string? action = null)
    {
        var normalizedOperation = (operation ?? "").Trim().ToLowerInvariant();
        var normalizedAction = (action ?? "").Trim().ToLowerInvariant();
        if (McpWriteOperations.IsForbidden(normalizedOperation))
        {
            return McpWriteApprovalLevel.ForbiddenRemote;
        }

        if (normalizedOperation == McpWriteOperations.AcknowledgeAlarms)
        {
            // 接手报警为低风险幂等写：对外归为"模拟执行"级别（不需要额外 high-risk 确认），保持历史调用兼容。
            return McpWriteApprovalLevel.Simulate;
        }

        if (normalizedOperation == McpWriteOperations.UpdateQualityIncident
            && normalizedAction is "review" or "reopen")
        {
            return McpWriteApprovalLevel.RequiresAdminApproval;
        }

        if (normalizedOperation is McpWriteOperations.CreateQualityIncident or McpWriteOperations.UpdateQualityIncident)
        {
            return McpWriteApprovalLevel.RequiresConfirmation;
        }

        if (!McpWriteOperations.IsAllowed(normalizedOperation))
        {
            return McpWriteApprovalLevel.ForbiddenRemote;
        }

        return McpWriteApprovalLevel.RequiresConfirmation;
    }

    /// <summary>管理员批准门禁：review / reopen 等敏感流转必须由 Administrator 执行。</summary>
    public static void RequireAdministrator(McpCallContext call, string operation, string action)
    {
        if (Classify(operation, action) != McpWriteApprovalLevel.RequiresAdminApproval)
        {
            return;
        }

        if (!call.Roles.Contains(AppRoles.Administrator, StringComparer.OrdinalIgnoreCase))
        {
            throw new McpException(AdministratorApprovalHint);
        }
    }

    public static bool RequiresConfirmation(string operation, string? action = null)
        => Classify(operation, action) is McpWriteApprovalLevel.RequiresConfirmation or McpWriteApprovalLevel.RequiresAdminApproval;
}

/// <summary>预览操作票：预览时返回操作编号与影响范围，正式写入时校验并消费，防止预览与执行内容不一致。</summary>
public sealed class McpWriteApprovalStore
{
    private readonly ConcurrentDictionary<string, McpWritePreviewTicket> _tickets = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;
    private readonly TimeSpan _ttl;

    public McpWriteApprovalStore(TimeProvider? clock = null, TimeSpan? ttl = null)
    {
        _clock = clock ?? TimeProvider.System;
        _ttl = ttl is { } custom && custom > TimeSpan.Zero ? custom : TimeSpan.FromMinutes(10);
    }

    public McpWritePreviewTicket Issue(string tool, string userName, string fingerprint, object impact)
    {
        Prune();
        var now = _clock.GetUtcNow();
        var ticket = new McpWritePreviewTicket(
            Guid.NewGuid().ToString("N"),
            tool,
            userName,
            fingerprint,
            impact,
            now,
            now.Add(_ttl));
        _tickets[ticket.OperationId] = ticket;
        return ticket;
    }

    public McpWritePreviewTicket Consume(string operationId, string tool, string userName, string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(operationId))
        {
            throw new McpException("缺少预览操作编号 previewOperationId，请先以 previewOnly=true 预览。");
        }

        Prune();
        if (!_tickets.TryGetValue(operationId.Trim(), out var ticket))
        {
            throw new McpException("预览操作编号不存在或已过期，请重新预览。");
        }

        if (!string.Equals(ticket.Tool, tool, StringComparison.Ordinal)
            || !string.Equals(ticket.UserName, userName, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(ticket.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            throw new McpException("预览操作编号与当前用户/工具/参数不匹配，请重新预览。");
        }

        if (ticket.ExpiresAt <= _clock.GetUtcNow())
        {
            _tickets.TryRemove(operationId.Trim(), out _);
            throw new McpException("预览操作编号已过期，请重新预览。");
        }

        _tickets.TryRemove(operationId.Trim(), out _);
        return ticket;
    }

    private void Prune()
    {
        var now = _clock.GetUtcNow();
        foreach (var pair in _tickets)
        {
            if (pair.Value.ExpiresAt <= now)
            {
                _tickets.TryRemove(pair.Key, out _);
            }
        }
    }
}
