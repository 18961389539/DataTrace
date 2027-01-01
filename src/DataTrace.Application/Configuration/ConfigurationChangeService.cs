using DataTrace.Application.Assets;
using DataTrace.Domain.Assets;
using DataTrace.Domain.Entities;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Identity;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;

namespace DataTrace.Application.Configuration;

public sealed class ConfigurationChangeService : IAtomicWorkOrderActivation, IConfigurationChanges
{
    private readonly IConfigRepository _repository;
    private readonly IAuditLogger _audit;
    private readonly IConfigurationAuthorizer? _authorizer;
    private readonly IDataMaintenanceBarrier? _maintenance;
    private readonly IRuntimeStatusHub? _status;
    private readonly ICurveBaselineCache? _baselines;
    private readonly ConfigurationDualReviewPolicy? _dualReviewPolicy;
    private readonly IConfigurationRuntimeReloadState _reload;
    private readonly IConfigurationVersionService? _versions;
    private readonly IConfigurationDualReviewService? _dualReview;
    private readonly IAssetManagementService? _assets;

    public ConfigurationChangeService(IConfigRepository repository, IAuditLogger audit)
        : this(repository, audit, null, null, null, null)
    {
    }

    public ConfigurationChangeService(
        IConfigRepository repository,
        IAuditLogger audit,
        IConfigurationAuthorizer? authorizer,
        IDataMaintenanceBarrier? maintenance,
        IRuntimeStatusHub? status,
        ICurveBaselineCache? baselines,
        ConfigurationDualReviewPolicy? dualReviewPolicy = null,
        IConfigurationRuntimeReloadState? reloadState = null,
        IConfigurationVersionService? versions = null,
        IConfigurationDualReviewService? dualReview = null,
        IAssetManagementService? assets = null)
    {
        _repository = repository;
        _audit = audit;
        _authorizer = authorizer;
        _maintenance = maintenance;
        _status = status;
        _baselines = baselines;
        _dualReviewPolicy = dualReviewPolicy;
        _reload = reloadState ?? new ConfigurationRuntimeReloadState();
        _versions = versions;
        _dualReview = dualReview;
        _assets = assets;
    }

    public Task SaveStationAsync(Station station, ConfigAudit audit, CancellationToken cancellationToken = default)
        => Change(
            async () =>
            {
                var previous = station.Id > 0
                    ? await _repository.GetStationAsync(station.Id, cancellationToken).ConfigureAwait(false)
                    : null;
                station.Id = await _repository.SaveStationAsync(SaveStationCommand.From(station), cancellationToken)
                    .ConfigureAwait(false);
                station.Code = station.Code.Trim();
                station.Name = station.Name.Trim();

                if (_assets is not null && previous is not null)
                {
                    var prevJson = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        previous.PlcConnectionId,
                        previous.TriggerAddress,
                        previous.DeviceStateAddress,
                        previous.DeviceStateMapJson,
                        previous.PalletCodeAddress,
                        previous.EventIdAddress
                    });
                    var newJson = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        station.PlcConnectionId,
                        station.TriggerAddress,
                        station.DeviceStateAddress,
                        station.DeviceStateMapJson,
                        station.PalletCodeAddress,
                        station.EventIdAddress
                    });
                    if (!string.Equals(prevJson, newJson, StringComparison.Ordinal))
                    {
                        await _assets.RecordPlcOrStationConfigChangeAsync(
                            station.PlcConnectionId,
                            station.Id,
                            PlcChangeType.AddressChanged,
                            prevJson,
                            newJson,
                            $"工站 {station.Code} 地址/PLC配置变更",
                            audit.UserName,
                            null,
                            cancellationToken).ConfigureAwait(false);
                    }
                }
            },
            audit,
            cancellationToken,
            previous => ConfigurationCandidateFactory.WithStation(previous, station));

    public Task DeleteStationAsync(int id, ConfigAudit audit, CancellationToken cancellationToken = default)
        => Change(
            () => _repository.DeleteStationAsync(id, cancellationToken),
            audit,
            cancellationToken,
            previous => ConfigurationCandidateFactory.WithoutStation(previous, id));

    public Task SaveTagAsync(TagDefinition tag, ConfigAudit audit, CancellationToken cancellationToken = default)
        => Change(
            async () =>
            {
                tag.Id = await _repository.SaveTagAsync(SaveTagCommand.From(tag), cancellationToken)
                    .ConfigureAwait(false);
                tag.Name = (tag.Name ?? "").Trim();
            },
            audit,
            cancellationToken,
            previous => ConfigurationCandidateFactory.WithTag(previous, tag));

    public Task DeleteTagAsync(int id, ConfigAudit audit, CancellationToken cancellationToken = default)
        => Change(
            () => _repository.DeleteTagAsync(id, cancellationToken),
            audit,
            cancellationToken,
            previous => ConfigurationCandidateFactory.WithoutTag(previous, id));

    public Task SaveTagsBatchAsync(
        IReadOnlyList<TagBatchChange> changes,
        ConfigAudit audit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(audit);
        if (changes.Count == 0)
        {
            return Task.CompletedTask;
        }

        var itemAudits = changes.Select(change => change.Audit).ToList();
        return ChangeCore(
            () => _repository.SaveTagsBatchAsync(changes, cancellationToken),
            audit,
            cancellationToken,
            previous => ApplyBatchCandidate(previous, changes),
            itemAudits);
    }

    private static AppConfigurationSnapshot ApplyBatchCandidate(
        AppConfigurationSnapshot previous,
        IReadOnlyList<TagBatchChange> changes)
    {
        var candidate = ConfigurationCandidateFactory.Clone(previous);
        var stations = candidate.Stations.ToList();
        foreach (var change in changes)
        {
            if (change.Tag is { } incoming)
            {
                var stationIndex = stations.FindIndex(station => station.Id == incoming.StationId);
                if (stationIndex < 0)
                {
                    continue;
                }

                var station = stations[stationIndex];
                var tags = station.Tags.ToList();
                foreach (var other in stations)
                {
                    if (other.Id != station.Id && incoming.Id > 0)
                    {
                        other.Tags = other.Tags.Where(tag => tag.Id != incoming.Id).ToList();
                    }
                }

                var copy = incoming.Clone();
                var index = copy.Id > 0 ? tags.FindIndex(tag => tag.Id == copy.Id) : -1;
                if (index >= 0)
                {
                    tags[index] = copy;
                }
                else
                {
                    if (copy.Id <= 0)
                    {
                        var allIds = stations.SelectMany(item => item.Tags).Select(tag => tag.Id).ToList();
                        copy.Id = allIds.Count == 0 ? 1 : allIds.Max() + 1;
                    }

                    tags.Add(copy);
                }

                station.Tags = tags;
            }
            else if (change.DeleteId is > 0)
            {
                foreach (var station in stations)
                {
                    if (station.Tags.Any(tag => tag.Id == change.DeleteId.Value))
                    {
                        station.Tags = station.Tags.Where(tag => tag.Id != change.DeleteId.Value).ToList();
                    }
                }
            }
        }

        return new AppConfigurationSnapshot
        {
            Settings = candidate.Settings,
            PlcConnections = candidate.PlcConnections,
            Stations = stations,
            Recipes = candidate.Recipes,
            ActiveRecipe = candidate.ActiveRecipe,
            Version = candidate.Version,
            ConfigurationRevisionId = candidate.ConfigurationRevisionId
        };
    }

    public Task SaveStationAlarmAsync(StationAlarmDefinition alarm, ConfigAudit audit, CancellationToken cancellationToken = default)
        => Change(
            async () =>
            {
                alarm.Id = await _repository.SaveStationAlarmAsync(SaveStationAlarmCommand.From(alarm), cancellationToken)
                    .ConfigureAwait(false);
                alarm.Name = (alarm.Name ?? "").Trim();
            },
            audit,
            cancellationToken,
            previous => ConfigurationCandidateFactory.WithAlarm(previous, alarm));

    public Task DeleteStationAlarmAsync(int id, ConfigAudit audit, CancellationToken cancellationToken = default)
        => Change(
            () => _repository.DeleteStationAlarmAsync(id, cancellationToken),
            audit,
            cancellationToken,
            previous => ConfigurationCandidateFactory.WithoutAlarm(previous, id));

    public Task SaveCurveAsync(CurveDefinition curve, ConfigAudit audit, CancellationToken cancellationToken = default)
        => Change(
            async () =>
            {
                curve.Id = await _repository.SaveCurveAsync(SaveCurveCommand.From(curve), cancellationToken)
                    .ConfigureAwait(false);
                curve.Code = curve.Code.Trim();
            },
            audit,
            cancellationToken,
            previous => ConfigurationCandidateFactory.WithCurve(previous, curve));

    public Task DeleteCurveAsync(int id, ConfigAudit audit, CancellationToken cancellationToken = default)
        => Change(
            () => _repository.DeleteCurveAsync(id, cancellationToken),
            audit,
            cancellationToken,
            previous => ConfigurationCandidateFactory.WithoutCurve(previous, id));

    public Task SaveCurveCriteriaAsync(int curveId, IReadOnlyList<CurveCriterion> criteria, ConfigAudit audit, CancellationToken cancellationToken = default)
        => Change(
            () => _repository.SaveCurveCriteriaAsync(curveId, criteria.Select(SaveCurveCriterionCommand.From).ToList(), cancellationToken),
            audit,
            cancellationToken,
            previous => ConfigurationCandidateFactory.WithCurveCriteria(previous, curveId, criteria));

    public Task SaveRecipeAsync(Recipe recipe, ConfigAudit audit, CancellationToken cancellationToken = default)
        => Change(
            () => _repository.SaveRecipeAsync(SaveRecipeCommand.From(recipe), cancellationToken),
            audit,
            cancellationToken,
            previous => ConfigurationCandidateFactory.WithRecipe(previous, recipe));

    public Task SaveRecipeLimitsAsync(int recipeId, IReadOnlyList<RecipeLimit> limits, ConfigAudit audit, CancellationToken cancellationToken = default)
        => Change(
            () => _repository.SaveRecipeLimitsAsync(recipeId, limits.Select(SaveRecipeLimitCommand.From).ToList(), cancellationToken),
            audit,
            cancellationToken,
            previous => ConfigurationCandidateFactory.WithRecipeLimits(previous, recipeId, limits));

    public Task DeleteRecipeAsync(int id, ConfigAudit audit, CancellationToken cancellationToken = default)
        => Change(
            () => _repository.DeleteRecipeAsync(id, cancellationToken),
            audit,
            cancellationToken,
            previous => ConfigurationCandidateFactory.WithoutRecipe(previous, id));

    public Task SetActiveRecipeAsync(int? recipeId, ConfigAudit audit, CancellationToken cancellationToken = default)
        => Change(
            () => _repository.SetActiveRecipeAsync(recipeId, cancellationToken),
            audit,
            cancellationToken,
            previous => ConfigurationCandidateFactory.WithActiveRecipe(previous, recipeId));

    public Task SavePlcConnectionAsync(PlcConnection connection, ConfigAudit audit, CancellationToken cancellationToken = default)
        => Change(
            async () =>
            {
                var previous = connection.Id > 0
                    ? await _repository.GetPlcConnectionAsync(connection.Id, cancellationToken).ConfigureAwait(false)
                    : null;
                connection.Id = await _repository.SavePlcConnectionAsync(SavePlcConnectionCommand.From(connection), cancellationToken)
                    .ConfigureAwait(false);
                connection.Name = connection.Name.Trim();

                if (_assets is not null && previous is not null)
                {
                    var prevJson = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        previous.Name,
                        previous.Brand,
                        previous.Host,
                        previous.Port,
                        previous.Enabled
                    });
                    var newJson = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        connection.Name,
                        connection.Brand,
                        connection.Host,
                        connection.Port,
                        connection.Enabled
                    });
                    if (!string.Equals(prevJson, newJson, StringComparison.Ordinal))
                    {
                        await _assets.RecordPlcOrStationConfigChangeAsync(
                            connection.Id,
                            null,
                            PlcChangeType.HostPortChanged,
                            prevJson,
                            newJson,
                            $"PLC {connection.Name} 连接配置变更",
                            audit.UserName,
                            null,
                            cancellationToken).ConfigureAwait(false);
                    }
                }
            },
            audit,
            cancellationToken,
            previous => ConfigurationCandidateFactory.WithPlc(previous, connection));

    public Task DeletePlcConnectionAsync(int id, ConfigAudit audit, CancellationToken cancellationToken = default)
        => Change(
            () => _repository.DeletePlcConnectionAsync(id, cancellationToken),
            audit,
            cancellationToken,
            previous => ConfigurationCandidateFactory.WithoutPlc(previous, id));

    public Task SaveSettingsAsync(SystemSettings settings, ConfigAudit audit, CancellationToken cancellationToken = default)
        => Change(
            () => _repository.SaveSettingsAsync(SaveSettingsCommand.From(settings), cancellationToken),
            audit,
            cancellationToken,
            previous => ConfigurationCandidateFactory.WithSettings(previous, settings));

    public Task SaveWorkOrderAsync(WorkOrder workOrder, ConfigAudit audit, CancellationToken cancellationToken = default)
        => ChangeBusinessData(() => _repository.SaveWorkOrderAsync(workOrder, cancellationToken), audit, cancellationToken);

    public Task DeleteWorkOrderAsync(int id, ConfigAudit audit, CancellationToken cancellationToken = default)
        => ChangeBusinessData(() => _repository.DeleteWorkOrderAsync(id, cancellationToken), audit, cancellationToken);

    public Task SetCurrentWorkOrderAsync(int? id, ConfigAudit audit, CancellationToken cancellationToken = default)
        => ChangeBusinessData(() => _repository.SetCurrentWorkOrderAsync(id, cancellationToken), audit, cancellationToken);

    public Task PauseWorkOrderAsync(int id, ConfigAudit audit, CancellationToken cancellationToken = default)
        => ChangeBusinessData(() => _repository.PauseWorkOrderAsync(id, cancellationToken), audit, cancellationToken);

    public Task CompleteWorkOrderAsync(int id, ConfigAudit audit, CancellationToken cancellationToken = default)
        => ChangeBusinessData(() => _repository.CompleteWorkOrderAsync(id, cancellationToken), audit, cancellationToken);

    public async Task<DataTrace.Application.Runtime.WorkOrderImportResult> ImportWorkOrdersAsync(
        IReadOnlyList<WorkOrder> orders,
        bool updateExisting,
        ConfigAudit audit,
        CancellationToken cancellationToken = default)
    {
        var result = new DataTrace.Application.Runtime.WorkOrderImportResult(0, 0, 0);
        await ChangeBusinessData(
            async () => result = await _repository.ImportWorkOrdersAsync(orders, updateExisting, cancellationToken).ConfigureAwait(false),
            audit,
            cancellationToken).ConfigureAwait(false);
        return result;
    }

    public async Task SetCurrentWorkOrderAndRecipeAsync(
        int? id,
        int? switchRecipeId,
        ConfigAudit workOrderAudit,
        ConfigAudit? recipeAudit = null,
        CancellationToken cancellationToken = default)
    {
        IAsyncDisposable? maintenanceLease = null;
        AppConfigurationSnapshot? previous = null;
        AppConfigurationSnapshot? current = null;
        var committed = false;
        try
        {
            if (_authorizer is not null)
            {
                await _authorizer.AuthorizePermissionAsync(workOrderAudit.UserName, AppPermission.ConfigModify, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (switchRecipeId is not null)
            {
                if (_maintenance is not null)
                {
                    maintenanceLease = await _maintenance.EnterReadAsync(cancellationToken).ConfigureAwait(false);
                }

                previous = await _repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
                _reload.EnsureBaseline(previous.Version, previous.ConfigurationRevisionId);
            }

            await _repository.InTransactionAsync(async token =>
            {
                await _repository.SetCurrentWorkOrderWithRecipeAsync(id, switchRecipeId, token).ConfigureAwait(false);
                await _audit.WriteAsync(
                        workOrderAudit.UserName,
                        workOrderAudit.Action,
                        workOrderAudit.EntityType,
                        workOrderAudit.EntityKey,
                        workOrderAudit.OldValue,
                        workOrderAudit.NewValue,
                        token)
                    .ConfigureAwait(false);
                if (recipeAudit is not null)
                {
                    await _audit.WriteAsync(
                            recipeAudit.UserName,
                            recipeAudit.Action,
                            recipeAudit.EntityType,
                            recipeAudit.EntityKey,
                            recipeAudit.OldValue,
                            recipeAudit.NewValue,
                            token)
                        .ConfigureAwait(false);
                }

                return true;
            }, cancellationToken).ConfigureAwait(false);
            committed = true;

            if (switchRecipeId is not null)
            {
                current = await _repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
                _reload.MarkCommitted(current.Version, current.ConfigurationRevisionId);
                PublishCommittedState(previous!, current);
                _reload.MarkLoaded(current.Version, current.ConfigurationRevisionId);
            }
        }
        catch (Exception ex)
        {
            if (committed)
            {
                var committedVersion = current?.Version ?? 0;
                _reload.MarkReloadFailed(ex.Message);
                throw new ConfigurationChangeFailedException(
                    $"配置已入库为 v{committedVersion}，但采集器尚未加载新版本（运行状态刷新失败：{ex.Message}）。" +
                    "请重新加载运行状态，无需重复提交配置。", ex);
            }

            throw new ConfigurationChangeFailedException($"改动已回滚或未写入：{ex.Message}", ex);
        }
        finally
        {
            if (maintenanceLease is not null)
            {
                await maintenanceLease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public Task RestoreRevisionAsync(long revisionId, ConfigAudit audit, CancellationToken cancellationToken = default)
        => Change(() => _repository.RestoreRevisionAsync(revisionId, cancellationToken), audit with
        {
            Action = "RestoreConfigurationRevision",
            EntityType = "ConfigurationRevision",
            EntityKey = revisionId.ToString(),
            Reason = string.IsNullOrWhiteSpace(audit.Reason) ? $"回滚到修订 {revisionId}" : audit.Reason
        }, cancellationToken);

    /// <summary>
    /// 配置写入 + 审计写入，同一个事务提交：要么都落库，要么都不落。
    /// </summary>
    /// <remarks>
    /// 顺序仍是"先配置、后审计"：反过来的话审计会记下一次并未发生的变更。
    /// 审计失败时抛 <see cref="ConfigurationChangeFailedException"/>（事务已回滚），
    /// 调用方的 catch 会按"失败"报告 —— 不会再出现"保存成功提示 + 审计缺失"并存。
    /// </remarks>
    private Task Change(
        Func<Task> save,
        ConfigAudit audit,
        CancellationToken cancellationToken,
        Func<AppConfigurationSnapshot, AppConfigurationSnapshot>? candidateFactory = null)
        => ChangeCore(save, audit, cancellationToken, candidateFactory, itemAudits: null);

    private async Task ChangeCore(
        Func<Task> save,
        ConfigAudit audit,
        CancellationToken cancellationToken,
        Func<AppConfigurationSnapshot, AppConfigurationSnapshot>? candidateFactory,
        IReadOnlyList<ConfigAudit>? itemAudits)
    {
        IAsyncDisposable? maintenanceLease = null;
        AppConfigurationSnapshot? previous = null;
        AppConfigurationSnapshot? current = null;
        var committed = false;
        try
        {
            var restoringRevision = string.Equals(audit.Action, "RestoreConfigurationRevision", StringComparison.Ordinal);
            if (_authorizer is not null)
            {
                // 常规配置写入需配置修改权限；整份回滚按配置发布级别（仅管理员）复核。
                await _authorizer.AuthorizePermissionAsync(
                    audit.UserName,
                    restoringRevision ? AppPermission.ConfigPublish : AppPermission.ConfigModify,
                    cancellationToken).ConfigureAwait(false);
            }
            if (_maintenance is not null)
            {
                // Restore replaces the entire configuration graph. Exclusive access drains any
                // in-flight collection and prevents another one starting during the replacement.
                maintenanceLease = restoringRevision
                    ? await _maintenance.EnterWriteAsync(cancellationToken).ConfigureAwait(false)
                    : await _maintenance.EnterReadAsync(cancellationToken).ConfigureAwait(false);
            }
            previous = await _repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            _reload.EnsureBaseline(previous.Version, previous.ConfigurationRevisionId);
            if (restoringRevision && previous.Settings.CollectEnabled)
                throw new InvalidOperationException("请先停用采集，再回滚完整配置修订；恢复期间不能继续采集。");
            if (_dualReviewPolicy?.Enabled == true && candidateFactory is not null && !restoringRevision)
            {
                var candidate = candidateFactory(previous);
                var validationErrors = await _repository.ValidateSnapshotAsync(candidate, cancellationToken).ConfigureAwait(false);
                var sessions = await _repository.GetActiveSessionSummariesAsync(cancellationToken).ConfigureAwait(false);
                var preview = ConfigurationDiffEngine.Analyze(previous, candidate, sessions, validationErrors, fullReplacement: false);
                var assessment = ConfigurationChangeClassifier.Classify(preview, _dualReviewPolicy);
                if (assessment.RequiresDualReview)
                {
                    throw new ConfigurationReviewRequiredException(
                        assessment,
                        $"该高影响变更不能直接保存，必须提交双人审核：{string.Join("、", assessment.Reasons)}；" +
                        $"受影响工站：{(assessment.AffectedStations.Count == 0 ? "无" : string.Join("、", assessment.AffectedStations))}；" +
                        $"在制件数：{assessment.InProgressCount}；生效时机：{assessment.EffectiveTiming}；" +
                        $"变更明细：{assessment.DescribeChanges()}");
                }
            }

            await _repository.InTransactionAsync(async token =>
            {
                // 并发控制：调用方读取配置时的版本号必须仍是当前版本；否则整笔回滚，绝不覆盖他人修改。
                if (audit.ExpectedVersion is { } expectedVersion)
                {
                    await _repository.EnsureCurrentVersionAsync(expectedVersion, token).ConfigureAwait(false);
                }

                await save().ConfigureAwait(false);
                if (itemAudits is { Count: > 0 })
                {
                    foreach (var itemAudit in itemAudits)
                    {
                        await _audit.WriteAsync(
                                itemAudit.UserName,
                                itemAudit.Action,
                                itemAudit.EntityType,
                                itemAudit.EntityKey,
                                itemAudit.OldValue,
                                itemAudit.NewValue,
                                token)
                            .ConfigureAwait(false);
                    }
                }

                await _audit.WriteAsync(
                        audit.UserName,
                        audit.Action,
                        audit.EntityType,
                        audit.EntityKey,
                        audit.OldValue,
                        audit.NewValue,
                        token)
                    .ConfigureAwait(false);
                await _repository.AppendRevisionAsync(audit, token).ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(false);
            committed = true;

            current = await _repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            _reload.MarkCommitted(current.Version, current.ConfigurationRevisionId);
            PublishCommittedState(previous!, current);
            _reload.MarkLoaded(current.Version, current.ConfigurationRevisionId);
        }
        catch (ConfigurationReviewRequiredException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (committed)
            {
                var committedVersion = current?.Version ?? 0;
                _reload.MarkReloadFailed(ex.Message);
                throw new ConfigurationChangeFailedException(
                    $"配置已入库为 v{committedVersion}，但采集器尚未加载新版本（运行状态刷新失败：{ex.Message}）。" +
                    "请重新加载运行状态，无需重复提交配置。", ex);
            }
            throw new ConfigurationChangeFailedException($"改动已回滚或未写入，配置未生效：{ex.Message}", ex);
        }
        finally
        {
            if (maintenanceLease is not null)
            {
                await maintenanceLease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task<ConfigurationReviewRecord> SubmitForReviewAsync(
        AppConfigurationSnapshot candidate,
        ConfigAudit audit,
        CancellationToken cancellationToken = default)
    {
        if (_versions is null || _dualReview is null)
        {
            throw new InvalidOperationException("当前配置写入服务未启用双人审核提交。");
        }

        if (_authorizer is not null)
        {
            await _authorizer.AuthorizePermissionAsync(audit.UserName, AppPermission.ConfigModify, cancellationToken)
                .ConfigureAwait(false);
        }

        var current = await _repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (audit.ExpectedVersion is { } expected)
        {
            await _repository.EnsureCurrentVersionAsync(expected, cancellationToken).ConfigureAwait(false);
        }

        var reason = string.IsNullOrWhiteSpace(audit.Reason)
            ? $"高影响配置变更：{audit.Action} {audit.EntityType} {audit.EntityKey}".Trim()
            : audit.Reason;
        var draft = await _versions.CreateDraftAsync(
            candidate,
            new ConfigurationDraftRequest(
                audit.UserName,
                reason,
                string.IsNullOrWhiteSpace(audit.Action) ? "UpdateConfiguration" : audit.Action,
                string.IsNullOrWhiteSpace(audit.EntityType) ? "Configuration" : audit.EntityType,
                audit.EntityKey,
                current.Version),
            cancellationToken).ConfigureAwait(false);
        var validated = await _versions.ValidateDraftAsync(draft.RevisionId, audit.UserName, reason, cancellationToken)
            .ConfigureAwait(false);
        return await _dualReview.SubmitAsync(validated, audit.UserName, cancellationToken).ConfigureAwait(false);
    }

    public Task<ConfigurationReloadStatus> GetRuntimeStatusAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(_reload.Status);

    public async Task<ConfigurationReloadStatus> ReloadRuntimeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var current = await _repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (current.Version <= 0)
            {
                return _reload.Status;
            }

            if (_reload.Status.CommittedVersion == 0)
            {
                _reload.EnsureBaseline(current.Version, current.ConfigurationRevisionId);
            }

            if (_status is not null)
            {
                _status.SetActiveRecipe(current.ActiveRecipe?.Code, current.ActiveRecipe?.Name);
                _status.NotifyChanged();
            }

            _reload.MarkLoaded(current.Version, current.ConfigurationRevisionId);
            return _reload.Status;
        }
        catch (Exception ex)
        {
            _reload.MarkReloadFailed(ex.Message);
            throw new ConfigurationChangeFailedException(
                $"重新加载运行配置失败（已入库版本保持不变）：{ex.Message}", ex);
        }
    }

    /// <summary>
    /// 业务档案写入（工单）：配置 + 审计同事务，但不生成配置修订、不重载采集器。
    /// </summary>
    /// <remarks>
    /// 工单不在 <see cref="AppConfigurationSnapshot"/> 里 —— 让它产生"空差分"修订会污染回滚链，
    /// 而回滚配置也不应该改变台账。
    /// </remarks>
    private async Task ChangeBusinessData(Func<Task> save, ConfigAudit audit, CancellationToken cancellationToken)
    {
        try
        {
            if (_authorizer is not null)
            {
                await _authorizer.AuthorizePermissionAsync(audit.UserName, AppPermission.ConfigModify, cancellationToken)
                    .ConfigureAwait(false);
            }
            await _repository.InTransactionAsync(async token =>
            {
                await save().ConfigureAwait(false);
                await _audit.WriteAsync(
                        audit.UserName,
                        audit.Action,
                        audit.EntityType,
                        audit.EntityKey,
                        audit.OldValue,
                        audit.NewValue,
                        token)
                    .ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new ConfigurationChangeFailedException($"改动已回滚或未写入：{ex.Message}", ex);
        }
    }

    private void PublishCommittedState(AppConfigurationSnapshot previous, AppConfigurationSnapshot current)
    {
        if (_status is not null)
        {
            _status.SetActiveRecipe(current.ActiveRecipe?.Code, current.ActiveRecipe?.Name);
            _status.NotifyChanged();
        }

        if (_baselines is null) return;
        var before = previous.Recipes.ToDictionary(x => x.Id, x => x.Code);
        foreach (var recipe in current.Recipes)
        {
            if (before.TryGetValue(recipe.Id, out var oldCode)
                && !string.Equals(oldCode, recipe.Code, StringComparison.Ordinal))
            {
                _baselines.RetagRecipeCode(oldCode, recipe.Code);
            }
        }
    }
}
