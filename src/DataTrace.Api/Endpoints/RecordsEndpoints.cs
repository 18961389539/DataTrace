using System.Text.RegularExpressions;
using DataTrace.Application.Runtime;
using DataTrace.Contracts;
using DataTrace.Contracts.Api;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace DataTrace.Api.Endpoints;

public static partial class RecordsEndpoints
{
    public static RouteGroupBuilder MapRecordsEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/records", QueryRecordsAsync)
            .WithName("QueryRecordsV1")
            .WithSummary("查询采集记录（游标分页）")
            .WithDescription("按时间范围、工站、托盘码、流水号、判定与型号筛选采集明细，使用不透明游标 cursor 翻页。")
            .RequireAuthorization(ApiPolicies.RecordsRead)
            .Produces<CursorPageResponse<CollectRecordApiDto>>(StatusCodes.Status200OK)
            .Produces<ApiErrorEnvelope>(StatusCodes.Status400BadRequest);

        group.MapGet("/records/{monthKey}/{recordId:long}", GetRecordDetailAsync)
            .WithName("GetRecordDetailV1")
            .WithSummary("获取单条采集记录详情")
            .RequireAuthorization(ApiPolicies.RecordsRead)
            .Produces<ApiResponse<CollectRecordApiDto>>(StatusCodes.Status200OK)
            .Produces<ApiErrorEnvelope>(StatusCodes.Status404NotFound);

        group.MapGet("/sessions", QuerySessionsAsync)
            .WithName("QuerySessionsV1")
            .WithSummary("查询托盘生产会话（游标分页）")
            .RequireAuthorization(ApiPolicies.RecordsRead)
            .Produces<CursorPageResponse<PalletSessionApiDto>>(StatusCodes.Status200OK)
            .Produces<ApiErrorEnvelope>(StatusCodes.Status400BadRequest);

        return group;
    }

    private static async Task<IResult> QueryRecordsAsync(
        HttpContext http,
        IRuntimeStore runtime,
        [FromQuery] DateTimeOffset? from,
        [FromQuery] DateTimeOffset? to,
        [FromQuery] int? stationId,
        [FromQuery] string? palletCode,
        [FromQuery] string? serialNo,
        [FromQuery] string? judgement,
        [FromQuery] short? resultCode,
        [FromQuery] bool onlyOutOfLimit = false,
        [FromQuery] string? recipeCode = null,
        [FromQuery] int take = 50,
        [FromQuery] string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var (fromLocal, toLocal) = ResolveRange(from, to);
        var pageSize = Math.Clamp(take, 1, 100);
        var request = new CollectQueryRequest
        {
            From = fromLocal,
            To = toLocal,
            StationId = stationId,
            PalletCode = string.IsNullOrWhiteSpace(palletCode) ? null : palletCode.Trim(),
            SerialNo = string.IsNullOrWhiteSpace(serialNo) ? null : serialNo.Trim(),
            Judgement = ParseJudgement(judgement),
            ResultCode = resultCode,
            OnlyOutOfLimit = onlyOutOfLimit,
            RecipeCode = recipeCode,
            Take = pageSize,
            AfterCursor = string.IsNullOrWhiteSpace(cursor) ? null : cursor.Trim()
        };

        var result = await runtime.QueryAsync(request, cancellationToken).ConfigureAwait(false);
        var items = result.Items
            .Select(x => ApiRoleFieldProjection.Project(ToRecordDto(x.MonthKey, x.Record, includeChildren: false), http.User))
            .ToList();

        return Results.Json(
            CursorPageResponse<CollectRecordApiDto>.Create(items, result.Total, pageSize, result.NextCursor),
            ContractJson.Default);
    }

    private static async Task<IResult> GetRecordDetailAsync(
        HttpContext http,
        IRuntimeStore runtime,
        string monthKey,
        long recordId,
        CancellationToken cancellationToken = default)
    {
        if (!MonthKeyRegex().IsMatch(monthKey))
        {
            throw new DataTraceApiException(ApiErrorCodes.Validation, "monthKey 格式必须为 yyyyMM。");
        }

        var record = await runtime.GetRecordAsync(monthKey, recordId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"记录 {monthKey}:{recordId} 不存在。");

        var dto = ApiRoleFieldProjection.Project(ToRecordDto(monthKey, record, includeChildren: true), http.User);
        return Results.Json(ApiResponse<CollectRecordApiDto>.Ok(dto, http.TraceIdentifier), ContractJson.Default);
    }

    private static async Task<IResult> QuerySessionsAsync(
        HttpContext http,
        IRuntimeStore runtime,
        [FromQuery] DateTimeOffset? from,
        [FromQuery] DateTimeOffset? to,
        [FromQuery] string? palletCode,
        [FromQuery] string? serialNo,
        [FromQuery] int take = 50,
        [FromQuery] string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var (fromLocal, toLocal) = ResolveRange(from, to);
        var pageSize = Math.Clamp(take, 1, 100);
        var skip = ApiCursor.DecodeSkip(cursor);

        var result = await runtime.QuerySessionsAsync(new SessionQueryRequest
        {
            From = fromLocal,
            To = toLocal,
            PalletCode = string.IsNullOrWhiteSpace(palletCode) ? null : palletCode.Trim(),
            SerialNo = string.IsNullOrWhiteSpace(serialNo) ? null : serialNo.Trim(),
            Skip = skip,
            Take = pageSize
        }, cancellationToken).ConfigureAwait(false);

        var items = result.Items.Select(x => ToSessionDto(x.MonthKey, x.Session, x.RecipeCode, x.RecordCount)).ToList();
        var nextCursor = ApiCursor.NextSkipCursor(skip, items.Count, result.Total);

        return Results.Json(
            CursorPageResponse<PalletSessionApiDto>.Create(items, result.Total, pageSize, nextCursor),
            ContractJson.Default);
    }

    internal static CollectRecordApiDto ToRecordDto(string monthKey, CollectRecord record, bool includeChildren)
        => new(
            monthKey,
            record.Id,
            record.PalletSessionId,
            record.SerialNo,
            record.PalletCode,
            record.StationId,
            record.StationCode,
            ToLocalOffset(record.TriggerTime),
            ToLocalOffset(record.CompleteTime),
            record.DurationMs,
            record.ResultCode,
            record.Judgement.ToString().ToLowerInvariant(),
            record.RecipeCode,
            record.ErrorMessage,
            PlcEndpoint: $"station:{record.StationId}/rev:{record.ConfigurationRevisionId}",
            DiagnosticsRaw: $"event={record.EventIdentity};rev={record.ConfigurationRevisionId}",
            OperatorNotes: record.ErrorMessage,
            SourceIp: "127.0.0.1",
            TagValues: includeChildren
                ? record.TagValues.Select(t => new RecordTagValueApiDto(
                    t.TagId,
                    t.TagName,
                    t.UnitSnapshot,
                    t.NumericValue,
                    t.TextValue,
                    t.IsOutOfLimit,
                    t.IsWarning,
                    t.LowerLimit,
                    t.UpperLimit,
                    t.WarningLowerLimit,
                    t.WarningUpperLimit)).ToList()
                : null,
            Curves: includeChildren
                ? record.Curves.Select(c => new RecordCurveSummaryApiDto(c.CurveCode, c.CurveName, c.PointCount, c.FileSize)).ToList()
                : null);

    private static PalletSessionApiDto ToSessionDto(string monthKey, PalletSession session, string recipeCode, int recordCount)
        => new(
            monthKey,
            session.Id,
            session.SerialNo,
            session.PalletCode,
            ToLocalOffset(session.StartTime),
            session.EndTime.HasValue ? ToLocalOffset(session.EndTime.Value) : null,
            session.Status.ToString().ToLowerInvariant(),
            session.Judgement.ToString().ToLowerInvariant(),
            session.FirstNgStationCode,
            session.FirstNgAt.HasValue ? ToLocalOffset(session.FirstNgAt.Value) : null,
            session.FirstNgResultCode,
            session.FirstNgReason,
            recipeCode,
            recordCount);

    private static (DateTime FromLocal, DateTime ToLocal) ResolveRange(DateTimeOffset? from, DateTimeOffset? to)
    {
        var end = (to ?? DateTimeOffset.Now).LocalDateTime;
        var start = (from ?? end.AddHours(-24)).LocalDateTime;
        if (start > end)
        {
            throw new DataTraceApiException(ApiErrorCodes.Validation, "起始时间 from 不能晚于截止时间 to。");
        }
        if ((end - start).TotalDays > 31)
        {
            throw new DataTraceApiException(ApiErrorCodes.Validation, "单次查询时间跨度不能超过 31 天。");
        }
        return (start, end);
    }

    private static Judgement? ParseJudgement(string? judgement)
    {
        if (string.IsNullOrWhiteSpace(judgement))
        {
            return null;
        }
        return judgement.Trim().ToLowerInvariant() switch
        {
            "ok" => Judgement.Ok,
            "ng" => Judgement.Ng,
            "none" => Judgement.None,
            _ => throw new DataTraceApiException(ApiErrorCodes.Validation, "judgement 仅支持 ok / ng / none。")
        };
    }

    private static DateTimeOffset ToLocalOffset(DateTime dt)
    {
        var offset = TimeZoneInfo.Local.GetUtcOffset(dt);
        return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Unspecified), offset);
    }

    [GeneratedRegex(@"^\d{6}$")]
    private static partial Regex MonthKeyRegex();
}
