using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Domain;
using DataTrace.Domain.Entities;

namespace DataTrace.Web.Services;

public enum StationPublishTrigger
{
    StationIdle = 0,
    ShiftChange = 1,
    ScheduledTime = 2
}

public enum StationPublishPlanStatus
{
    Pending = 0,
    WaitingForCollectionStop = 1,
    Published = 2,
    Failed = 3,
    Canceled = 4
}

public sealed record StationPublishPlan(
    string Id,
    long DraftId,
    int ExpectedVersion,
    string StationCode,
    string Reason,
    string Actor,
    StationPublishTrigger Trigger,
    DateTime? DueAt,
    DateTime CreatedAt,
    StationPublishPlanStatus Status,
    string? Message = null,
    DateTime? UpdatedAt = null,
    long? PublishedRevisionId = null,
    int? PublishedVersion = null);

public interface IStationPublishPlanStore
{
    Task<IReadOnlyList<StationPublishPlan>> ListAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(StationPublishPlan plan, CancellationToken cancellationToken = default);
    Task DeleteAsync(string id, CancellationToken cancellationToken = default);
}

/// <summary>本地 JSON 文件保存发布计划，重启后仍保留待执行的计划。</summary>
public sealed class FileStationPublishPlanStore : IStationPublishPlanStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public FileStationPublishPlanStore(string path)
    {
        _path = path;
    }

    public async Task<IReadOnlyList<StationPublishPlan>> ListAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadUnsafeAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(StationPublishPlan plan, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var plans = (await ReadUnsafeAsync(cancellationToken).ConfigureAwait(false)).ToList();
            var index = plans.FindIndex(item => item.Id == plan.Id);
            if (index >= 0)
            {
                plans[index] = plan;
            }
            else
            {
                plans.Add(plan);
            }

            await WriteUnsafeAsync(plans, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var plans = (await ReadUnsafeAsync(cancellationToken).ConfigureAwait(false))
                .Where(item => item.Id != id)
                .ToList();
            await WriteUnsafeAsync(plans, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<List<StationPublishPlan>> ReadUnsafeAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
        {
            return [];
        }

        try
        {
            await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var plans = await JsonSerializer.DeserializeAsync<List<StationPublishPlan>>(stream, JsonOptions, cancellationToken)
                .ConfigureAwait(false);
            return plans ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private async Task WriteUnsafeAsync(List<StationPublishPlan> plans, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = $"{_path}.{Guid.NewGuid():N}.tmp";
        await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(stream, plans, JsonOptions, cancellationToken).ConfigureAwait(false);
        }

        File.Move(temp, _path, overwrite: true);
    }
}

/// <summary>测试与轻量场景使用的内存存储。</summary>
public sealed class MemoryStationPublishPlanStore : IStationPublishPlanStore
{
    private readonly object _gate = new();
    private readonly List<StationPublishPlan> _plans = [];

    public Task<IReadOnlyList<StationPublishPlan>> ListAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<StationPublishPlan>>(_plans.ToList());
        }
    }

    public Task SaveAsync(StationPublishPlan plan, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var index = _plans.FindIndex(item => item.Id == plan.Id);
            if (index >= 0)
            {
                _plans[index] = plan;
            }
            else
            {
                _plans.Add(plan);
            }
        }

        return Task.CompletedTask;
    }

    public Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _plans.RemoveAll(item => item.Id == id);
        }

        return Task.CompletedTask;
    }
}

/// <summary>发布计划生效窗口判定：工站空闲、换班时刻、指定时间，且系统要求发布时采集已停用。</summary>
public static class StationPublishPlanRules
{
    public static DateTime NextShiftBoundary(DateTime now, SystemSettings settings)
        => ShiftWindow.Containing(now, settings.ShiftStartHour, settings.ShiftLengthHours).End;

    public static bool IsDue(
        StationPublishPlan plan,
        DateTime now,
        IReadOnlyList<ActiveSessionSummary> activeSessions,
        SystemSettings settings,
        bool collectEnabled,
        out string? waitReason)
    {
        waitReason = null;
        if (plan.Status is not (StationPublishPlanStatus.Pending or StationPublishPlanStatus.WaitingForCollectionStop))
        {
            return false;
        }

        switch (plan.Trigger)
        {
            case StationPublishTrigger.StationIdle:
                {
                    var busy = activeSessions
                        .Where(session => string.IsNullOrWhiteSpace(plan.StationCode)
                                          || string.Equals(session.StationCode, plan.StationCode, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (busy.Count > 0)
                    {
                        waitReason = $"工站 {plan.StationCode} 仍有 {busy.Count} 件在制托盘，等待空闲";
                        return false;
                    }

                    break;
                }
            case StationPublishTrigger.ShiftChange:
                {
                    var due = plan.DueAt ?? NextShiftBoundary(plan.CreatedAt, settings);
                    if (now < due)
                    {
                        waitReason = $"等待换班时刻 {due:MM-dd HH:mm}";
                        return false;
                    }

                    break;
                }
            case StationPublishTrigger.ScheduledTime:
                {
                    if (plan.DueAt is null || now < plan.DueAt)
                    {
                        waitReason = plan.DueAt is null
                            ? "发布计划缺少执行时间"
                            : $"等待计划时间 {plan.DueAt:MM-dd HH:mm}";
                        return false;
                    }

                    break;
                }
        }

        if (collectEnabled)
        {
            waitReason = "已到计划窗口，等待停用采集后发布（完整配置发布不能在采集中替换）";
            return false;
        }

        return true;
    }
}
