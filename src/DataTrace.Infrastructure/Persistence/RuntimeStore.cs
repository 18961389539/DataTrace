using System.Text.Json;
using DataTrace.Application.Alarms;
using DataTrace.Application.Reporting;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Runtime;
using DataTrace.Domain.StateMachines;
using DataTrace.Domain.Time;
using DataTrace.Domain.ValueObjects;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

// 按职责拆成 partial 多文件：写入本文件，查询见 RuntimeStore.Queries.cs，
// 报表/统计见 RuntimeStore.Analytics.cs，按月保留见 RuntimeStore.Retention.cs。
public sealed partial class RuntimeStore : IRuntimeStore, ICollectStagedWriter
{
    private static readonly JsonSerializerOptions IndexIntentJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly RuntimeDbFactory _factory;

    private readonly ICurveFileStore _curves;

    private readonly IActiveSessionStore _activeSessions;

    private readonly RuntimeQueryService _queries;
    private readonly IStorageConsistencyTracker? _consistencyTracker;
    private readonly IBusinessTimeZoneProvider? _businessTimeZoneProvider;
    private readonly TimeProvider _clock;

    public RuntimeStore(
        RuntimeDbFactory factory,
        ICurveFileStore curves,
        IActiveSessionStore activeSessions,
        RuntimeQueryService? queryService = null,
        IStorageConsistencyTracker? consistencyTracker = null,
        IBusinessTimeZoneProvider? businessTimeZoneProvider = null,
        TimeProvider? timeProvider = null)
    {
        _factory = factory;
        _curves = curves;
        _activeSessions = activeSessions;
        _queries = queryService ?? new RuntimeQueryService(factory);
        _consistencyTracker = consistencyTracker;
        _businessTimeZoneProvider = businessTimeZoneProvider;
        _clock = timeProvider ?? TimeProvider.System;
    }

    /// <summary>本次查询采用的业务时区：请求显式指定优先，其次系统固定时区，最后继承宿主时区。</summary>
    private BusinessTimeZone ResolveBusinessTimeZone(string? requestTimeZoneId)
    {
        if (!string.IsNullOrWhiteSpace(requestTimeZoneId))
        {
            return BusinessTimeZone.Resolve(requestTimeZoneId);
        }

        if (_businessTimeZoneProvider is not null)
        {
            return _businessTimeZoneProvider.Current;
        }

        var configured = _factory.ReadConfiguredBusinessTimeZoneId();
        return BusinessTimeZone.Resolve(configured);
    }

    /// <summary>
    /// 将查询边界换算为 UTC 区间：若调用方已显式传入 DateTimeKind.Utc，则直接作为 UTC；
    /// 否则视为业务时区墙钟，按固定业务时区换算成 UTC，不随宿主时区漂移。
    /// </summary>
    private static (DateTime FromUtc, DateTime ToUtc) ResolveUtcRange(
        BusinessTimeZone businessZone,
        DateTime from,
        DateTime to)
    {
        if (from.Kind == DateTimeKind.Utc && to.Kind == DateTimeKind.Utc)
        {
            return (from, to);
        }

        var fromUtc = from.Kind == DateTimeKind.Utc
            ? from
            : businessZone.ToUtc(from, AmbiguousTimeResolution.Earlier, rejectInvalidTime: false).UtcDateTime;
        var toUtc = to.Kind == DateTimeKind.Utc
            ? to
            : businessZone.ToUtc(to, AmbiguousTimeResolution.Later, rejectInvalidTime: false).UtcDateTime;
        return (fromUtc, toUtc);
    }
}
