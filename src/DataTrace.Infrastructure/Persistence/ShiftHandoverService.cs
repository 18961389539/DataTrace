using DataTrace.Application.Configuration;
using DataTrace.Application.Quality;
using DataTrace.Domain;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// 智能交接班报告服务：草稿生成/刷新、人工补充、交接事项维护、下一班确认接收与未完成事项自动延续。
/// 报告保存在配置库；生成内容只读取月库与配置库，不修改原始记录与判定。
/// </summary>
public sealed class ShiftHandoverService : IShiftHandoverService
{
    private readonly IDbContextFactory<ConfigDbContext> _factory;
    private readonly IShiftHandoverContentGenerator _generator;
    private readonly IConfigRepository _config;
    private readonly IAuditLogger _audit;
    private readonly TimeProvider _clock;

    public ShiftHandoverService(
        IDbContextFactory<ConfigDbContext> factory,
        IShiftHandoverContentGenerator generator,
        IConfigRepository config,
        IAuditLogger audit,
        TimeProvider? clock = null)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _generator = generator ?? throw new ArgumentNullException(nameof(generator));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<ShiftHandoverShiftOption>> ListShiftsAsync(
        DateTime now,
        int count = 8,
        CancellationToken cancellationToken = default)
    {
        count = Math.Clamp(count, 1, 30);
        var (startHour, lengthHours) = await ShiftSettingsAsync(cancellationToken).ConfigureAwait(false);
        var current = ShiftWindow.Containing(now, startHour, lengthHours);
        var windows = new List<ShiftWindow>(count);
        for (var index = 0; index < count; index++)
        {
            var start = current.Start.AddHours(-index * lengthHours);
            windows.Add(new ShiftWindow(start, start.AddHours(lengthHours)));
        }

        var codes = windows.Select(window => ShiftHandoverLabels.ShiftCode(window.Start)).ToList();
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var reports = await db.ShiftHandoverReports.AsNoTracking()
            .Where(report => codes.Contains(report.ShiftCode))
            .Select(report => new { report.Id, report.ShiftCode, report.Status, report.AcknowledgedBy })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var byCode = reports.ToDictionary(item => item.ShiftCode, StringComparer.OrdinalIgnoreCase);
        return windows.Select(window =>
        {
            var code = ShiftHandoverLabels.ShiftCode(window.Start);
            byCode.TryGetValue(code, out var report);
            return new ShiftHandoverShiftOption(
                window.Start,
                window.End,
                code,
                ShiftHandoverLabels.FormatShiftLabel(window.Start, window.End),
                window.End <= now,
                report?.Id,
                report?.Status,
                report?.AcknowledgedBy);
        }).ToList();
    }

    public async Task<ShiftHandoverReportDetail?> GetByShiftAsync(string shiftCode, CancellationToken cancellationToken = default)
    {
        var code = shiftCode?.Trim() ?? "";
        if (code.Length == 0)
        {
            return null;
        }

        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var report = await db.ShiftHandoverReports.AsNoTracking()
            .Include(item => item.Anomalies)
            .Include(item => item.Items)
            .FirstOrDefaultAsync(item => item.ShiftCode == code, cancellationToken)
            .ConfigureAwait(false);
        return report is null ? null : Map(report);
    }

    public async Task<ShiftHandoverReportDetail> GenerateDraftAsync(
        DateTime shiftStart,
        DateTime shiftEnd,
        string actor,
        CancellationToken cancellationToken = default)
    {
        ValidateWindow(shiftStart, shiftEnd);
        actor = RequireActor(actor);
        var shiftCode = ShiftHandoverLabels.ShiftCode(shiftStart);
        await using (var checkDb = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var existing = await FindByCodeAsync(checkDb, shiftCode, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                return Map(existing);
            }
        }

        var now = _clock.GetLocalNow().DateTime;
        var content = await _generator.GenerateAsync(shiftStart, shiftEnd, now, cancellationToken).ConfigureAwait(false);
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var raced = await FindByCodeAsync(db, shiftCode, cancellationToken).ConfigureAwait(false);
        if (raced is not null)
        {
            return Map(raced);
        }

        var previous = await db.ShiftHandoverReports.AsNoTracking()
            .Include(item => item.Items)
            .Where(item => item.ShiftEnd <= shiftStart)
            .OrderByDescending(item => item.ShiftEnd)
            .ThenByDescending(item => item.Id)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var report = new ShiftHandoverReport
        {
            ShiftCode = shiftCode,
            ShiftLabel = ShiftHandoverLabels.FormatShiftLabel(shiftStart, shiftEnd),
            ShiftName = ShiftHandoverLabels.ShiftName(shiftStart, shiftEnd),
            ShiftStart = shiftStart,
            ShiftEnd = shiftEnd,
            Status = ShiftHandoverStatus.Draft,
            GeneratedAt = now,
            GeneratedBy = actor,
            UpdatedAt = now,
            AutoSummary = content.AutoSummary,
            ManualSupplement = "",
            PlannedQuantity = content.Metrics.PlannedQuantity,
            ActualQuantity = content.Metrics.ActualQuantity,
            GoodQuantity = content.Metrics.GoodQuantity,
            DefectQuantity = content.Metrics.DefectQuantity,
            UnresolvedAlarmCount = content.Metrics.UnresolvedAlarmCount,
            PendingMesCount = content.Metrics.PendingMesCount
        };
        var sortOrder = 0;
        foreach (var anomaly in content.Anomalies)
        {
            report.Anomalies.Add(NewAnomaly(report.Id, anomaly, sortOrder++));
        }

        var autoSourceKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var draft in content.AutoItems)
        {
            if (!string.IsNullOrWhiteSpace(draft.SourceKey))
            {
                autoSourceKeys.Add(draft.SourceKey);
            }

            report.Items.Add(new ShiftHandoverItem
            {
                Origin = ShiftHandoverItemOrigin.Auto,
                Status = ShiftHandoverItemStatus.Open,
                Text = Truncate(draft.Text, 1000),
                LinkUrl = SafeLink(draft.LinkUrl),
                LinkLabel = StrictTruncate(draft.LinkLabel, 80),
                SourceKey = StrictTruncate(draft.SourceKey, 160),
                CreatedAt = now,
                CreatedBy = actor
            });
        }

        if (previous is not null)
        {
            foreach (var item in previous.Items
                         .Where(item => item.Status == ShiftHandoverItemStatus.Open)
                         .OrderBy(item => item.Id))
            {
                // 本班自动建议已覆盖同一来源时不再重复延续；其余未完事项自动带入本班草稿。
                if (!string.IsNullOrWhiteSpace(item.SourceKey) && autoSourceKeys.Contains(item.SourceKey))
                {
                    continue;
                }

                report.Items.Add(new ShiftHandoverItem
                {
                    Origin = ShiftHandoverItemOrigin.CarriedOver,
                    Status = ShiftHandoverItemStatus.Open,
                    Text = Truncate(item.Text, 1000),
                    LinkUrl = SafeLink(item.LinkUrl),
                    LinkLabel = StrictTruncate(item.LinkLabel, 80),
                    SourceKey = StrictTruncate(item.SourceKey, 160),
                    CarriedOverFromReportId = previous.Id,
                    CarriedOverFromShiftLabel = previous.ShiftLabel,
                    CreatedAt = now,
                    CreatedBy = actor
                });
            }
        }

        db.ShiftHandoverReports.Add(report);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // 后台自动生成与页面同时生成同一班次时，以先落库的报告为准。
            await using var reloadDb = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var existing = await FindByCodeAsync(reloadDb, shiftCode, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                return Map(existing);
            }

            throw;
        }

        await SafeAuditAsync(
            actor,
            "Generate",
            "ShiftHandoverReport",
            shiftCode,
            null,
            $"status=Draft;anomalies={report.Anomalies.Count};items={report.Items.Count};carried={report.Items.Count(item => item.Origin == ShiftHandoverItemOrigin.CarriedOver)}",
            cancellationToken).ConfigureAwait(false);
        return await LoadDetailAsync(report.Id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ShiftHandoverReportDetail?> EnsureCompletedShiftDraftAsync(
        DateTime now,
        string actor = "系统",
        CancellationToken cancellationToken = default)
    {
        actor = RequireActor(actor);
        var (startHour, lengthHours) = await ShiftSettingsAsync(cancellationToken).ConfigureAwait(false);
        var current = ShiftWindow.Containing(now, startHour, lengthHours);
        var previousStart = current.Start.AddHours(-lengthHours);
        var previousEnd = current.Start;
        var code = ShiftHandoverLabels.ShiftCode(previousStart);
        await using (var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var existing = await FindByCodeAsync(db, code, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                return Map(existing);
            }
        }

        return await GenerateDraftAsync(previousStart, previousEnd, actor, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ShiftHandoverReportDetail> RefreshDraftAsync(long reportId, string actor, CancellationToken cancellationToken = default)
    {
        actor = RequireActor(actor);
        var now = _clock.GetLocalNow().DateTime;
        string shiftCode;
        int anomalyCount;
        await using (var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var report = await db.ShiftHandoverReports
                .Include(item => item.Anomalies)
                .Include(item => item.Items)
                .FirstOrDefaultAsync(item => item.Id == reportId, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException("交接班报告不存在");
            EnsureDraft(report);
            var content = await _generator.GenerateAsync(report.ShiftStart, report.ShiftEnd, now, cancellationToken).ConfigureAwait(false);
            report.PlannedQuantity = content.Metrics.PlannedQuantity;
            report.ActualQuantity = content.Metrics.ActualQuantity;
            report.GoodQuantity = content.Metrics.GoodQuantity;
            report.DefectQuantity = content.Metrics.DefectQuantity;
            report.UnresolvedAlarmCount = content.Metrics.UnresolvedAlarmCount;
            report.PendingMesCount = content.Metrics.PendingMesCount;
            report.AutoSummary = content.AutoSummary;
            report.UpdatedAt = now;

            db.ShiftHandoverAnomalies.RemoveRange(report.Anomalies);
            report.Anomalies.Clear();
            var sortOrder = 0;
            foreach (var anomaly in content.Anomalies)
            {
                db.ShiftHandoverAnomalies.Add(NewAnomaly(report.Id, anomaly, sortOrder++));
            }

            anomalyCount = content.Anomalies.Count;
            var existingAuto = report.Items
                .Where(item => item.Origin == ShiftHandoverItemOrigin.Auto)
                .GroupBy(item => item.SourceKey ?? item.Text, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            var matched = new HashSet<long>();
            foreach (var draft in content.AutoItems)
            {
                var key = draft.SourceKey ?? draft.Text;
                if (existingAuto.TryGetValue(key, out var existing))
                {
                    existing.Text = Truncate(draft.Text, 1000);
                    existing.LinkUrl = SafeLink(draft.LinkUrl);
                    existing.LinkLabel = StrictTruncate(draft.LinkLabel, 80);
                    existing.SourceKey = StrictTruncate(draft.SourceKey, 160);
                    matched.Add(existing.Id);
                }
                else
                {
                    var created = new ShiftHandoverItem
                    {
                        ReportId = report.Id,
                        Origin = ShiftHandoverItemOrigin.Auto,
                        Status = ShiftHandoverItemStatus.Open,
                        Text = Truncate(draft.Text, 1000),
                        LinkUrl = SafeLink(draft.LinkUrl),
                        LinkLabel = StrictTruncate(draft.LinkLabel, 80),
                        SourceKey = StrictTruncate(draft.SourceKey, 160),
                        CreatedAt = now,
                        CreatedBy = actor
                    };
                    db.ShiftHandoverItems.Add(created);
                    // EF 关系修复会把新对象加入 report.Items；把临时键一并标记为已匹配，避免被下面的旧事项清理误删。
                    matched.Add(created.Id);
                }
            }

            foreach (var obsolete in report.Items
                         .Where(item => item.Origin == ShiftHandoverItemOrigin.Auto && !matched.Contains(item.Id))
                         .ToList())
            {
                db.ShiftHandoverItems.Remove(obsolete);
            }

            shiftCode = report.ShiftCode;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await SafeAuditAsync(actor, "Refresh", "ShiftHandoverReport", shiftCode, null, $"anomalies={anomalyCount}", cancellationToken).ConfigureAwait(false);
        return await LoadDetailAsync(reportId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ShiftHandoverReportDetail> UpdateManualSupplementAsync(
        long reportId,
        string text,
        string actor,
        CancellationToken cancellationToken = default)
    {
        actor = RequireActor(actor);
        var clean = (text ?? "").Trim();
        if (clean.Length > 4000)
        {
            throw new ArgumentException("人工补充不能超过 4000 字", nameof(text));
        }

        var now = _clock.GetLocalNow().DateTime;
        string shiftCode;
        string old;
        await using (var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var report = await db.ShiftHandoverReports.FirstOrDefaultAsync(item => item.Id == reportId, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException("交接班报告不存在");
            EnsureDraft(report);
            old = report.ManualSupplement;
            report.ManualSupplement = clean;
            report.UpdatedAt = now;
            shiftCode = report.ShiftCode;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await SafeAuditAsync(actor, "UpdateManualSupplement", "ShiftHandoverReport", shiftCode, old, clean, cancellationToken).ConfigureAwait(false);
        return await LoadDetailAsync(reportId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ShiftHandoverReportDetail> AddItemAsync(
        long reportId,
        string text,
        string? linkUrl,
        string actor,
        CancellationToken cancellationToken = default)
    {
        actor = RequireActor(actor);
        var clean = (text ?? "").Trim();
        if (clean.Length == 0)
        {
            throw new ArgumentException("交接事项内容不能为空", nameof(text));
        }

        if (clean.Length > 1000)
        {
            throw new ArgumentException("交接事项不能超过 1000 字", nameof(text));
        }

        var now = _clock.GetLocalNow().DateTime;
        string shiftCode;
        await using (var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var report = await db.ShiftHandoverReports.FirstOrDefaultAsync(item => item.Id == reportId, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException("交接班报告不存在");
            EnsureDraft(report);
            db.ShiftHandoverItems.Add(new ShiftHandoverItem
            {
                ReportId = report.Id,
                Origin = ShiftHandoverItemOrigin.Manual,
                Status = ShiftHandoverItemStatus.Open,
                Text = clean,
                LinkUrl = SafeLink(linkUrl),
                CreatedAt = now,
                CreatedBy = actor
            });
            report.UpdatedAt = now;
            shiftCode = report.ShiftCode;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await SafeAuditAsync(actor, "AddItem", "ShiftHandoverReport", shiftCode, null, clean, cancellationToken).ConfigureAwait(false);
        return await LoadDetailAsync(reportId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ShiftHandoverReportDetail> SetItemStatusAsync(
        long reportId,
        long itemId,
        ShiftHandoverItemStatus status,
        string actor,
        CancellationToken cancellationToken = default)
    {
        actor = RequireActor(actor);
        var now = _clock.GetLocalNow().DateTime;
        string shiftCode;
        string change;
        await using (var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var report = await db.ShiftHandoverReports
                .Include(item => item.Items)
                .FirstOrDefaultAsync(item => item.Id == reportId, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException("交接班报告不存在");
            EnsureDraft(report);
            var item = report.Items.FirstOrDefault(entry => entry.Id == itemId)
                ?? throw new InvalidOperationException("交接事项不存在");
            var old = item.Status;
            item.Status = status;
            if (status == ShiftHandoverItemStatus.Completed)
            {
                item.CompletedAt = now;
                item.CompletedBy = actor;
            }
            else
            {
                item.CompletedAt = null;
                item.CompletedBy = null;
            }

            report.UpdatedAt = now;
            shiftCode = report.ShiftCode;
            change = $"{item.Id}:{old}->{status}";
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await SafeAuditAsync(
            actor,
            status == ShiftHandoverItemStatus.Completed ? "CompleteItem" : "ReopenItem",
            "ShiftHandoverReport",
            shiftCode,
            null,
            change,
            cancellationToken).ConfigureAwait(false);
        return await LoadDetailAsync(reportId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ShiftHandoverReportDetail> DeleteItemAsync(long reportId, long itemId, string actor, CancellationToken cancellationToken = default)
    {
        actor = RequireActor(actor);
        var now = _clock.GetLocalNow().DateTime;
        string shiftCode;
        string removed;
        await using (var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var report = await db.ShiftHandoverReports
                .Include(item => item.Items)
                .FirstOrDefaultAsync(item => item.Id == reportId, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException("交接班报告不存在");
            EnsureDraft(report);
            var item = report.Items.FirstOrDefault(entry => entry.Id == itemId)
                ?? throw new InvalidOperationException("交接事项不存在");
            db.ShiftHandoverItems.Remove(item);
            report.UpdatedAt = now;
            shiftCode = report.ShiftCode;
            removed = $"{item.Id}:{item.Text}";
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await SafeAuditAsync(actor, "DeleteItem", "ShiftHandoverReport", shiftCode, removed, null, cancellationToken).ConfigureAwait(false);
        return await LoadDetailAsync(reportId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ShiftHandoverReportDetail> AcknowledgeAsync(
        long reportId,
        string actor,
        string? note,
        CancellationToken cancellationToken = default)
    {
        actor = RequireActor(actor);
        var cleanNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (cleanNote is { Length: > 1000 })
        {
            throw new ArgumentException("接收备注不能超过 1000 字", nameof(note));
        }

        var now = _clock.GetLocalNow().DateTime;
        string shiftCode;
        await using (var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var report = await db.ShiftHandoverReports
                .Include(item => item.Anomalies)
                .Include(item => item.Items)
                .FirstOrDefaultAsync(item => item.Id == reportId, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException("交接班报告不存在");
            if (report.Status == ShiftHandoverStatus.Acknowledged)
            {
                return Map(report);
            }

            report.Status = ShiftHandoverStatus.Acknowledged;
            report.AcknowledgedBy = actor;
            report.AcknowledgedAt = now;
            report.AcknowledgeNote = cleanNote;
            report.UpdatedAt = now;
            shiftCode = report.ShiftCode;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await SafeAuditAsync(actor, "Acknowledge", "ShiftHandoverReport", shiftCode, ShiftHandoverStatus.Draft.ToString(), $"Acknowledged;note={cleanNote ?? ""}", cancellationToken).ConfigureAwait(false);
        return await LoadDetailAsync(reportId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ShiftHandoverReportDetail> LoadDetailAsync(long reportId, CancellationToken cancellationToken)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var report = await db.ShiftHandoverReports.AsNoTracking()
            .Include(item => item.Anomalies)
            .Include(item => item.Items)
            .FirstOrDefaultAsync(item => item.Id == reportId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("交接班报告不存在");
        return Map(report);
    }

    private async Task<(int StartHour, int LengthHours)> ShiftSettingsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            ShiftWindow.Normalize(snapshot.Settings.ShiftStartHour, snapshot.Settings.ShiftLengthHours, out var hour, out var length);
            return (hour, length);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShiftWindow.Normalize(SystemDefaults.ShiftStartHour, SystemDefaults.ShiftLengthHours, out var hour, out var length);
            return (hour, length);
        }
    }

    private static async Task<ShiftHandoverReport?> FindByCodeAsync(
        ConfigDbContext db,
        string shiftCode,
        CancellationToken cancellationToken)
        => await db.ShiftHandoverReports.AsNoTracking()
            .Include(item => item.Anomalies)
            .Include(item => item.Items)
            .FirstOrDefaultAsync(item => item.ShiftCode == shiftCode, cancellationToken)
            .ConfigureAwait(false);

    private static ShiftHandoverAnomaly NewAnomaly(long reportId, ShiftHandoverAnomalyDraft anomaly, int sortOrder)
        => new()
        {
            ReportId = reportId,
            Kind = anomaly.Kind,
            Title = Truncate(anomaly.Title, 300),
            Detail = anomaly.Detail ?? "",
            LinkUrl = SafeLink(anomaly.LinkUrl),
            LinkLabel = StrictTruncate(anomaly.LinkLabel, 80),
            SortOrder = sortOrder
        };

    private static ShiftHandoverReportDetail Map(ShiftHandoverReport report)
        => new(
            report.Id,
            report.ShiftCode,
            report.ShiftLabel,
            report.ShiftName,
            report.ShiftStart,
            report.ShiftEnd,
            report.Status,
            report.GeneratedAt,
            report.GeneratedBy,
            report.UpdatedAt,
            report.AutoSummary,
            report.ManualSupplement,
            new ShiftHandoverMetrics(
                report.PlannedQuantity,
                report.ActualQuantity,
                report.GoodQuantity,
                report.DefectQuantity,
                report.UnresolvedAlarmCount,
                report.PendingMesCount),
            report.AcknowledgedBy,
            report.AcknowledgedAt,
            report.AcknowledgeNote,
            report.Anomalies
                .OrderBy(item => item.SortOrder)
                .ThenBy(item => item.Id)
                .Select(item => new ShiftHandoverAnomalyDetail(
                    item.Id, item.Kind, item.Title, item.Detail, item.LinkUrl, item.LinkLabel, item.SortOrder))
                .ToList(),
            report.Items
                .OrderBy(item => item.Id)
                .Select(item => new ShiftHandoverItemDetail(
                    item.Id, item.Origin, item.Status, item.Text, item.LinkUrl, item.LinkLabel, item.SourceKey,
                    item.CarriedOverFromReportId, item.CarriedOverFromShiftLabel,
                    item.CreatedAt, item.CreatedBy, item.CompletedAt, item.CompletedBy))
                .ToList());

    private async Task SafeAuditAsync(
        string actor,
        string action,
        string entityType,
        string entityKey,
        string? oldValue,
        string? newValue,
        CancellationToken cancellationToken)
    {
        try
        {
            await _audit.WriteAsync(actor, action, entityType, entityKey, oldValue, newValue, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 审计留痕失败不能掩盖已保存的业务结果；页面与日志仍可另外追溯。
        }
    }

    private static void ValidateWindow(DateTime shiftStart, DateTime shiftEnd)
    {
        if (shiftEnd <= shiftStart)
        {
            throw new ArgumentException("班次结束时间必须晚于开始时间", nameof(shiftEnd));
        }
    }

    private static string RequireActor(string actor)
    {
        var clean = (actor ?? "").Trim();
        if (clean.Length == 0)
        {
            throw new ArgumentException("操作人不能为空", nameof(actor));
        }

        return clean.Length <= 128 ? clean : clean[..128];
    }

    private static void EnsureDraft(ShiftHandoverReport report)
    {
        if (report.Status != ShiftHandoverStatus.Draft)
        {
            throw new InvalidOperationException("交接班报告已确认接收，不能再修改");
        }
    }

    private static string? SafeLink(string? url)
    {
        var clean = (url ?? "").Trim();
        if (clean.Length == 0 || clean.Length > 500)
        {
            return null;
        }

        return clean.StartsWith('/') && !clean.StartsWith("//", StringComparison.Ordinal) ? clean : null;
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];

    private static string? StrictTruncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var clean = value.Trim();
        return clean.Length <= maxLength ? clean : clean[..maxLength];
    }
}
