using System.ComponentModel;
using System.Globalization;
using DataTrace.Application.Alarms;
using DataTrace.Application.Quality;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Enums;
using DataTrace.Mcp.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace DataTrace.Mcp.Tools;

/// <summary>
/// 二期写入工具。没有 McpServerToolType 标记：只有 Mcp:AllowWrites=true 时由 Web 显式注册，
/// 关闭时连 tools/list 都不会出现。每个写入动作统一校验：MCP 启用、允许写入、write scope、
/// 用户角色、操作白名单、幂等键、并发版本，重要操作还需 confirm=true，并记录成功/拒绝/失败审计。
/// PLC 写入、用户管理、配置保存、备份恢复不开放。
/// </summary>
public sealed class WriteTools(
    IAlarmIncidents alarms,
    IQualityIncidentService incidents,
    McpWriteIdempotencyStore idempotency,
    McpCallContext call,
    ToolAudit audit,
    McpWriteApprovalStore? approvalStore = null)
{
    [McpServerTool(Name = "acknowledge_alarms", Destructive = false, Idempotent = true)]
    [Description("接手一条或多条报警。必须提供 requestId 幂等键与 expectedVersion（未接手状态固定传 0）；已接手的视为成功。最多 50 条。需要 MCP 启用、允许写入、write scope 与对应角色。")]
    [Authorize(Policy = McpPolicies.Write)]
    public async Task<McpToolResult<AlarmAckDto>> AcknowledgeAlarms(
        [Description("客户端生成的幂等键 GUID")] Guid requestId,
        [Description("报警主键列表，最多 50 条")] long[] ids,
        [Description("并发版本：报警接手固定传 0（未接手状态）")] int expectedVersion,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteWriteAsync(McpWriteOperations.AcknowledgeAlarms, requestId, async () =>
        {
            call.RequireWriteOperation(McpWriteOperations.AcknowledgeAlarms);
            var permission = AlarmPermissions.Evaluate(AlarmOperation.Acknowledge, call.Roles);
            if (!permission.Allowed)
            {
                throw new McpException(permission.DenialReason ?? "当前账号没有接手报警的权限。");
            }
            call.RequireIdempotencyKey(requestId);
            call.RequireExpectedVersion(expectedVersion);
            if (expectedVersion != 0)
            {
                throw new McpException("报警接手仅支持 expectedVersion=0（未接手状态）。");
            }

            var distinct = (ids ?? []).Distinct().ToArray();
            if (distinct.Length == 0)
            {
                throw new McpException("ids 不能为空。");
            }
            if (distinct.Length > 50)
            {
                throw new McpException("一次最多接手 50 条报警。");
            }

            var fingerprint = $"ids={string.Join(',', distinct)};v={expectedVersion}";
            if (idempotency.TryReplay<AlarmAckDto>(
                    McpWriteOperations.AcknowledgeAlarms, requestId, fingerprint, out var replay))
            {
                return McpResults.Ok(
                    call,
                    replay!.Data,
                    new { requestId, ids = distinct, expectedVersion },
                    replay.Warnings,
                    elapsedMs: call.ElapsedMs);
            }

            var result = await alarms.AcknowledgeManyAsync(distinct, call.UserName, cancellationToken)
                .ConfigureAwait(false);
            var warnings = new List<string>();
            if (result.Missing > 0)
            {
                warnings.Add($"{result.Missing} 条报警不存在或已关闭。");
            }
            if (!string.IsNullOrWhiteSpace(result.AuditError))
            {
                warnings.Add($"业务审计写入失败：{call.SanitizeError(result.AuditError)}");
            }
            var dto = new AlarmAckDto(result.Taken, result.AlreadyTaken, result.Missing, result.AuditError);
            idempotency.Save(McpWriteOperations.AcknowledgeAlarms, requestId, fingerprint, dto, warnings);
            await audit.RecordAsync("acknowledge_alarms", "Success", result.Taken,
                    new { requestId, expectedVersion, ids = distinct, result.AlreadyTaken, result.Missing },
                    cancellationToken)
                .ConfigureAwait(false);
            return McpResults.Ok(
                call,
                dto,
                new { requestId, ids = distinct, expectedVersion },
                warnings);
        }, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = "create_quality_incident", Destructive = true, Idempotent = true)]
    [Description("创建质量异常单（重要操作，必须传 confirm=true；可先传 previewOnly=true 预览影响范围并获取操作编号）。requestId 为幂等键，重试时保持不变；新建固定传 expectedVersion=0。需要 MCP 启用、允许写入、write scope 与对应角色。")]
    [Authorize(Policy = McpPolicies.Write)]
    public async Task<McpToolResult<QualityIncidentMutationDto>> CreateQualityIncident(
        [Description("客户端生成的幂等键 GUID")] Guid requestId,
        [Description("并发版本：新建固定传 0")] int expectedVersion,
        [Description("月份键 yyyyMM")] string monthKey,
        [Description("关联采集记录主键；不关联时传 0")] long recordId,
        [Description("标题")] string title,
        [Description("问题描述")] string description,
        [Description("重要操作确认，必须传 true（预览模式可省略）")] bool confirm,
        [Description("严重度：Low / Medium / High / Critical")] string severity = "Medium",
        [Description("工站主键")] int? stationId = null,
        [Description("工站编码")] string? stationCode = null,
        [Description("型号编码")] string? recipeCode = null,
        [Description("关联报警主键")] long? sourceAlarmId = null,
        [Description("影响范围起始时间，ISO 8601 带偏移")] DateTimeOffset? scopeFrom = null,
        [Description("影响范围截止时间，ISO 8601 带偏移")] DateTimeOffset? scopeTo = null,
        [Description("仅预览影响范围与操作编号，不写入")] bool previewOnly = false,
        [Description("预览返回的操作编号；确认写入时携带以校验参数一致")] string? previewOperationId = null,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteWriteAsync(McpWriteOperations.CreateQualityIncident, requestId, async () =>
        {
            call.RequireWriteOperation(McpWriteOperations.CreateQualityIncident);
            call.RequireIdempotencyKey(requestId);
            call.RequireExpectedVersion(expectedVersion);
            if (expectedVersion != 0)
            {
                throw new McpException("新建质量异常单固定传 expectedVersion=0。");
            }
            if (!previewOnly)
            {
                call.RequireConfirmation(McpWriteOperations.CreateQualityIncident, confirm);
            }
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(description))
            {
                throw new McpException("title 与 description 不能为空。");
            }
            if (monthKey.Length != 6 || !monthKey.All(char.IsAsciiDigit))
            {
                throw new McpException("monthKey 必须是 yyyyMM 格式。");
            }

            var parsedSeverity = ParseSeverity(severity);
            var trimmedTitle = title.Trim();
            var trimmedDescription = description.Trim();
            var trimmedStationCode = string.IsNullOrWhiteSpace(stationCode) ? null : stationCode.Trim();
            var trimmedRecipeCode = string.IsNullOrWhiteSpace(recipeCode) ? null : recipeCode.Trim();
            var fingerprint = string.Join('|',
                monthKey,
                recordId.ToString(CultureInfo.InvariantCulture),
                trimmedTitle,
                trimmedDescription,
                parsedSeverity.ToString(),
                stationId?.ToString(CultureInfo.InvariantCulture) ?? "",
                trimmedStationCode ?? "",
                trimmedRecipeCode ?? "",
                sourceAlarmId?.ToString(CultureInfo.InvariantCulture) ?? "",
                scopeFrom?.ToString("O", CultureInfo.InvariantCulture) ?? "",
                scopeTo?.ToString("O", CultureInfo.InvariantCulture) ?? "");

            if (previewOnly)
            {
                var impact = new
                {
                    monthKey,
                    recordId,
                    title = trimmedTitle,
                    description = trimmedDescription,
                    severity = parsedSeverity.ToString(),
                    stationId,
                    stationCode = trimmedStationCode,
                    recipeCode = trimmedRecipeCode,
                    sourceAlarmId,
                    scopeFrom,
                    scopeTo,
                    createsNewIncident = true,
                    linksRecord = recordId > 0,
                    linksAlarm = sourceAlarmId.HasValue,
                    requiresConfirmation = true,
                    approvalLevel = McpWriteApprovalPolicy.Classify(McpWriteOperations.CreateQualityIncident).ToString()
                };
                var ticket = approvalStore?.Issue(
                    McpWriteOperations.CreateQualityIncident, call.UserName, fingerprint, impact)
                    ?? new McpWritePreviewTicket(
                        $"preview-{requestId:N}", McpWriteOperations.CreateQualityIncident, call.UserName, fingerprint,
                        impact, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(10));
                await audit.RecordAsync("create_quality_incident", "Preview", 0,
                        new { requestId, expectedVersion, monthKey, recordId, operationId = ticket.OperationId },
                        cancellationToken)
                    .ConfigureAwait(false);
                return McpResults.Ok(
                    call,
                    new QualityIncidentMutationDto(
                        0, 0, "Preview", "Preview",
                        OperationId: ticket.OperationId,
                        Preview: true,
                        ApprovalLevel: McpWriteApprovalLevel.RequiresConfirmation.ToString(),
                        Impact: impact),
                    new { requestId, expectedVersion, monthKey, recordId, previewOnly = true },
                    ["预览模式：未写入数据。确认后携带 previewOperationId 并传 confirm=true 执行。"],
                    elapsedMs: call.ElapsedMs);
            }

            if (idempotency.TryReplay<QualityIncidentMutationDto>(
                    McpWriteOperations.CreateQualityIncident, requestId, fingerprint, out var replay))
            {
                return McpResults.Ok(
                    call,
                    replay!.Data,
                    new { requestId, expectedVersion, monthKey, recordId, severity = parsedSeverity.ToString() },
                    replay.Warnings,
                    elapsedMs: call.ElapsedMs);
            }

            if (!string.IsNullOrWhiteSpace(previewOperationId))
            {
                if (approvalStore is null)
                {
                    throw new McpException("服务端未启用预览操作编号校验，请重新预览。");
                }
                approvalStore.Consume(
                    previewOperationId, McpWriteOperations.CreateQualityIncident, call.UserName, fingerprint);
            }

            var request = new CreateQualityIncidentRequest
            {
                RequestId = requestId,
                MonthKey = monthKey,
                RecordId = recordId,
                Title = trimmedTitle,
                Description = trimmedDescription,
                Severity = parsedSeverity,
                StationId = stationId,
                StationCode = trimmedStationCode,
                RecipeCode = trimmedRecipeCode,
                SourceAlarmId = sourceAlarmId,
                ScopeFrom = scopeFrom?.ToLocalTime().DateTime,
                ScopeTo = scopeTo?.ToLocalTime().DateTime
            };

            long id;
            try
            {
                id = await incidents.CreateAsync(request, call.Actor, cancellationToken).ConfigureAwait(false);
            }
            catch (QualityIncidentConflictException ex)
            {
                throw new McpException($"该 requestId 已处理：{call.SanitizeError(ex.Message)}");
            }

            var details = await incidents.GetAsync(id, cancellationToken).ConfigureAwait(false);
            var dto = new QualityIncidentMutationDto(
                id,
                details?.Incident.Version ?? 0,
                details?.Incident.Status.ToString() ?? QualityIncidentStatus.Open.ToString(),
                details is null
                    ? QualityWorkflowStep.Taken.ToString()
                    : QualityIncidentWorkflow.ResolveStep(details.Incident.Status, details.Incident.WorkflowStep).ToString(),
                OperationId: requestId.ToString("N"),
                Preview: false,
                ApprovalLevel: McpWriteApprovalLevel.RequiresConfirmation.ToString());
            idempotency.Save(
                McpWriteOperations.CreateQualityIncident,
                requestId,
                fingerprint,
                dto,
                []);
            await audit.RecordAsync("create_quality_incident", "Success", 1,
                    new
                    {
                        requestId,
                        expectedVersion,
                        confirm,
                        id,
                        monthKey,
                        recordId,
                        title = trimmedTitle,
                        severity = parsedSeverity.ToString()
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            return McpResults.Ok(
                call,
                dto,
                new { requestId, expectedVersion, monthKey, recordId, severity = parsedSeverity.ToString() });
        }, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = "update_quality_incident", Destructive = true, Idempotent = false)]
    [Description("流转质量异常单：take 接手、assign 指派、add_note 记录措施、submit_review 提交复核、review 复核、reopen 重开。必须带 requestId 幂等键与 expectedVersion；review 与 reopen 为重要操作，必须传 confirm=true。需要 MCP 启用、允许写入、write scope 与对应角色。")]
    [Authorize(Policy = McpPolicies.Write)]
    public async Task<McpToolResult<QualityIncidentMutationDto>> UpdateQualityIncident(
        [Description("客户端生成的幂等键 GUID")] Guid requestId,
        [Description("异常单主键")] long id,
        [Description("动作：take / assign / add_note / submit_review / review / reopen")] string action,
        [Description("客户端读到的版本号，用于并发冲突检测")] int expectedVersion,
        [Description("assign 的负责人用户名")] string? owner = null,
        [Description("add_note 的措施；submit_review 的措施")] string? actionTaken = null,
        [Description("备注；review 的复核意见；reopen 的原因")] string? comment = null,
        [Description("submit_review 的原因分类")] string? causeCategory = null,
        [Description("submit_review 的验证结果")] string? verificationResult = null,
        [Description("submit_review 关联的月份键 yyyyMM")] string? monthKey = null,
        [Description("submit_review 关联的记录主键")] long recordId = 0,
        [Description("review 是否通过")] bool approved = false,
        [Description("review 与 reopen 为重要操作，必须传 true")] bool confirm = false,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteWriteAsync(McpWriteOperations.UpdateQualityIncident, requestId, async () =>
        {
            call.RequireWriteOperation(McpWriteOperations.UpdateQualityIncident);
            call.RequireIdempotencyKey(requestId);
            call.RequireExpectedVersion(expectedVersion);
            var normalized = (action ?? "").Trim().ToLowerInvariant();
            if (normalized is not ("take" or "assign" or "add_note" or "submit_review" or "review" or "reopen"))
            {
                throw new McpException(
                    "action 只能是 take、assign、add_note、submit_review、review 或 reopen。");
            }
            if (normalized is "review" or "reopen")
            {
                McpWriteApprovalPolicy.RequireAdministrator(call, McpWriteOperations.UpdateQualityIncident, normalized);
                call.RequireConfirmation($"update_quality_incident:{normalized}", confirm);
            }

            var fingerprint = string.Join('|',
                id.ToString(CultureInfo.InvariantCulture),
                normalized,
                expectedVersion.ToString(CultureInfo.InvariantCulture),
                owner?.Trim() ?? "",
                actionTaken?.Trim() ?? "",
                comment?.Trim() ?? "",
                causeCategory?.Trim() ?? "",
                verificationResult?.Trim() ?? "",
                monthKey?.Trim() ?? "",
                recordId.ToString(CultureInfo.InvariantCulture),
                approved ? "1" : "0");
            if (idempotency.TryReplay<QualityIncidentMutationDto>(
                    McpWriteOperations.UpdateQualityIncident, requestId, fingerprint, out var replay))
            {
                return McpResults.Ok(
                    call,
                    replay!.Data,
                    new { requestId, id, action = normalized, expectedVersion },
                    replay.Warnings,
                    elapsedMs: call.ElapsedMs);
            }

            try
            {
                switch (normalized)
                {
                    case "take":
                        await incidents.TakeAsync(id, expectedVersion, call.Actor, cancellationToken).ConfigureAwait(false);
                        break;
                    case "assign":
                        Require(owner, "owner");
                        await incidents.AssignAsync(id, owner!.Trim(), expectedVersion, call.Actor, cancellationToken)
                            .ConfigureAwait(false);
                        break;
                    case "add_note":
                        Require(actionTaken, "actionTaken");
                        await incidents.AddWorkNoteAsync(id, new QualityIncidentActionCommand
                        {
                            ActionTaken = actionTaken!.Trim(),
                            Comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim()
                        }, expectedVersion, call.Actor, cancellationToken).ConfigureAwait(false);
                        break;
                    case "submit_review":
                        Require(causeCategory, "causeCategory");
                        Require(actionTaken, "actionTaken");
                        Require(verificationResult, "verificationResult");
                        Require(monthKey, "monthKey");
                        await incidents.SubmitForReviewAsync(id, new QualityIncidentReviewSubmission
                        {
                            CauseCategory = causeCategory!.Trim(),
                            ActionTaken = actionTaken!.Trim(),
                            VerificationResult = verificationResult!.Trim(),
                            MonthKey = monthKey!.Trim(),
                            RecordId = recordId
                        }, expectedVersion, call.Actor, cancellationToken).ConfigureAwait(false);
                        break;
                    case "review":
                        Require(comment, "comment");
                        await incidents.ReviewAsync(id, new QualityIncidentReviewCommand
                        {
                            Approved = approved,
                            Comment = comment!.Trim()
                        }, expectedVersion, call.Actor, cancellationToken).ConfigureAwait(false);
                        break;
                    case "reopen":
                        Require(comment, "comment");
                        await incidents.ReopenAsync(id, comment!.Trim(), expectedVersion, call.Actor, cancellationToken)
                            .ConfigureAwait(false);
                        break;
                }
            }
            catch (QualityIncidentOperationException ex)
            {
                throw new McpException(call.SanitizeError(ex.Message) ?? "质量异常单操作失败。");
            }

            var details = await incidents.GetAsync(id, cancellationToken).ConfigureAwait(false)
                ?? throw new McpException($"质量异常单 {id} 不存在。");
            var approvalLevel = McpWriteApprovalPolicy.Classify(McpWriteOperations.UpdateQualityIncident, normalized);
            var dto = new QualityIncidentMutationDto(
                details.Incident.Id,
                details.Incident.Version,
                details.Incident.Status.ToString(),
                QualityIncidentWorkflow.ResolveStep(details.Incident.Status, details.Incident.WorkflowStep).ToString(),
                OperationId: requestId.ToString("N"),
                Preview: false,
                ApprovalLevel: approvalLevel.ToString());
            idempotency.Save(
                McpWriteOperations.UpdateQualityIncident,
                requestId,
                fingerprint,
                dto,
                []);
            await audit.RecordAsync("update_quality_incident", "Success", 1,
                    new { requestId, id, action = normalized, expectedVersion, confirm, owner, approved },
                    cancellationToken)
                .ConfigureAwait(false);
            return McpResults.Ok(
                call,
                dto,
                new { requestId, id, action = normalized, expectedVersion });
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>写入统一入口：异常时补写 Denied/Failed 审计，再原样抛出。</summary>
    private async Task<McpToolResult<T>> ExecuteWriteAsync<T>(
        string tool,
        Guid requestId,
        Func<Task<McpToolResult<T>>> action,
        CancellationToken cancellationToken)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (McpException ex)
        {
            await audit.RecordAsync(
                    tool,
                    "Denied",
                    0,
                    new { requestId, errorType = ex.GetType().Name, error = McpSensitiveData.ForAudit(ex) },
                    CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await audit.RecordAsync(
                    tool,
                    "Failed",
                    0,
                    new { requestId, errorType = ex.GetType().Name, error = McpSensitiveData.ForAudit(ex) },
                    CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
    }

    private static void Require(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new McpException($"{name} 不能为空。");
        }
    }

    private static QualityIncidentSeverity ParseSeverity(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            null or "" or "medium" => QualityIncidentSeverity.Medium,
            "low" => QualityIncidentSeverity.Low,
            "high" => QualityIncidentSeverity.High,
            "critical" => QualityIncidentSeverity.Critical,
            _ => throw new McpException("severity 只能是 Low、Medium、High 或 Critical。")
        };
}
