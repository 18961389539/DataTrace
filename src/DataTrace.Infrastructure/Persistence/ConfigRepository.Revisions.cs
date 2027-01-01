using System.Globalization;
using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Domain;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.StateMachines;
using DataTrace.Domain.Validation;
using DataTrace.Domain.ValueObjects;
using DataTrace.Infrastructure.Configuration;
using DataTrace.Plc.Addresses;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

partial class ConfigRepository
{
    private static readonly JsonSerializerOptions RevisionJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles,
        WriteIndented = false
    };

    public async Task<IReadOnlyList<ConfigurationRevisionSummary>> GetRevisionHistoryAsync(
        int skip = 0,
        int take = 50,
        CancellationToken cancellationToken = default)
    {
        if (skip < 0) throw new ArgumentOutOfRangeException(nameof(skip));
        if (take is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(take));
        return await ReadAsync(async db => (IReadOnlyList<ConfigurationRevisionSummary>)await db.ConfigurationRevisions
            .AsNoTracking()
            // 草稿与待发布草稿不属于历史已发布版本，避免污染回滚链与界面列表。
            .Where(x => x.Status != ConfigurationVersionState.Draft && x.Status != ConfigurationVersionState.Validated)
            .OrderByDescending(x => x.Id)
            .Skip(skip)
            .Take(take)
            .Select(x => new ConfigurationRevisionSummary(
                x.Id, x.ConfigVersion, x.CreatedAt, x.UserName, x.Reason, x.Action,
                x.EntityType, x.EntityKey, x.ValidationResult, x.ParentRevisionId, x.DiffJson,
                x.Status, x.ContentHash, x.PublishedAt, x.BaseVersion,
                x.RolloutStage, x.SourceDraftId, x.PilotStationsJson,
                x.VerificationStatus, x.VerificationSummaryJson, x.VerifiedAt, x.RollbackRecommendationJson))
            .ToListAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    public Task<ConfigurationRevision?> GetRevisionAsync(long revisionId, CancellationToken cancellationToken = default)
        => ReadAsync(db => db.ConfigurationRevisions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == revisionId, cancellationToken), cancellationToken);

    /// <summary>
    /// 把当前完整配置写入一个新的 Published 修订：完整事务内由调用方保证配置、审计与本修订同生共死。
    /// </summary>
    public async Task AppendRevisionAsync(ConfigAudit audit, CancellationToken cancellationToken = default)
    {
        var latest = await _db.ConfigurationRevisions
            .Where(x => x.Status != ConfigurationVersionState.Draft && x.Status != ConfigurationVersionState.Validated)
            .OrderByDescending(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var counter = await _db.ConfigVersions.Select(x => (int?)x.Version)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? 0;
        var now = DateTime.Now;
        var restoring = string.Equals(audit.Action, "RestoreConfigurationRevision", StringComparison.Ordinal);
        long? restoredRevisionId = restoring && long.TryParse(audit.EntityKey, out var targetId) ? targetId : null;
        var actor = string.IsNullOrWhiteSpace(audit.UserName) ? "system" : audit.UserName.Trim();
        var reason = string.IsNullOrWhiteSpace(audit.Reason) ? "未提供原因" : audit.Reason.Trim();

        var revision = new ConfigurationRevision
        {
            ConfigVersion = counter,
            BaseVersion = latest?.ConfigVersion,
            CreatedAt = now,
            PublishedAt = now,
            UserName = actor,
            Reason = reason,
            Action = audit.Action,
            EntityType = audit.EntityType,
            EntityKey = audit.EntityKey,
            ValidationResult = "Passed: full snapshot, relational and address validation",
            Status = ConfigurationVersionState.Published,
            RolloutStage = ConfigurationRolloutStage.Full,
            VerificationStatus = ConfigurationVerificationStatus.Pending,
            // A rollback revision points at the selected immutable revision it restores.
            // The detailed diff still records the immediately preceding revision in its JSON.
            ParentRevisionId = restoring ? restoredRevisionId : latest?.Id
        };
        _db.ConfigurationRevisions.Add(revision);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var current = await LoadSnapshotAsync(_db, counter, cancellationToken).ConfigureAwait(false);
        if (SettingsLimits.Error(current.Settings) is { } settingsError)
            throw new InvalidDataException($"配置修订设置校验失败：{settingsError}");
        ValidateRevisionSnapshot(latest?.Id ?? 0, current);

        var bundle = ConfigurationSnapshotComponents.Build(current);
        var snapshotJson = JsonSerializer.Serialize(current, RevisionJsonOptions);
        var previousSnapshot = string.IsNullOrWhiteSpace(latest?.SnapshotJson)
            ? null
            : DeserializeSnapshot(latest.SnapshotJson, latest.Id);
        var activeSessions = await LoadActiveSessionSummariesAsync(_db, cancellationToken).ConfigureAwait(false);
        var impact = ConfigurationDiffEngine.ComputeImpact(previousSnapshot, current, activeSessions);

        revision.SnapshotJson = snapshotJson;
        revision.ComponentsJson = ConfigurationSnapshotJson.Serialize(bundle);
        revision.ContentHash = bundle.ContentHash;
        revision.DiffJson = ConfigurationRevisionDiff.Build(latest?.SnapshotJson, snapshotJson, latest?.Id);
        revision.ImpactScopeJson = ConfigurationSnapshotJson.Serialize(impact);

        // 生命周期：新版本发布时旧 Published 版本退出；回滚时旧版本与目标版本都标记 RolledBack。
        var published = await _db.ConfigurationRevisions
            .Where(x => x.Id != revision.Id && x.Status == ConfigurationVersionState.Published)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var previous in published)
        {
            TransitionConfigurationVersion(
                previous,
                restoring ? ConfigurationVersionTransitions.TriggerRollback : ConfigurationVersionTransitions.TriggerDeprecate,
                actor,
                now,
                restoring
                    ? $"配置回滚到修订 #{restoredRevisionId?.ToString(CultureInfo.InvariantCulture) ?? "?"}，当前版本被取代"
                    : $"被配置版本 v{counter} 取代");
        }

        if (restoredRevisionId is { } restoreId)
        {
            var target = await _db.ConfigurationRevisions
                .FirstOrDefaultAsync(x => x.Id == restoreId, cancellationToken).ConfigureAwait(false);
            if (target is not null
                && target.Status is ConfigurationVersionState.Published or ConfigurationVersionState.Deprecated)
            {
                TransitionConfigurationVersion(
                    target,
                    ConfigurationVersionTransitions.TriggerRollback,
                    actor,
                    now,
                    $"作为回滚目标被修订 #{revision.Id} 恢复");
            }
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RestoreRevisionAsync(long revisionId, CancellationToken cancellationToken = default)
    {
        var revision = await _db.ConfigurationRevisions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == revisionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"配置修订 {revisionId} 不存在");
        if (revision.Status is ConfigurationVersionState.Draft or ConfigurationVersionState.Validated)
        {
            throw new InvalidOperationException($"修订 #{revisionId} 处于 {revision.Status} 状态，尚未发布，不能作为回滚目标。");
        }

        var snapshot = DeserializeSnapshot(revision.SnapshotJson, revisionId);
        if (snapshot.Settings is null)
            throw new InvalidDataException($"配置修订 {revisionId} 缺少系统设置");
        if (SettingsLimits.Error(snapshot.Settings) is { } settingsError)
            throw new InvalidDataException($"配置修订 {revisionId} 的系统设置无效：{settingsError}");
        ValidateRevisionSnapshot(revisionId, snapshot);
        await ReplaceConfigurationGraphAsync(snapshot, cancellationToken).ConfigureAwait(false);
        await BumpVersionAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>把一个完整快照替换进在线配置表；调用方负责事务、版本递增与修订落库。</summary>
    private async Task ReplaceConfigurationGraphAsync(AppConfigurationSnapshot snapshot, CancellationToken cancellationToken)
    {
        var positions = snapshot.Stations.SelectMany(x => x.Positions).ToList();
        var tags = snapshot.Stations.SelectMany(x => x.Tags).ToList();
        var alarms = snapshot.Stations.SelectMany(x => x.Alarms).ToList();
        var curves = snapshot.Stations.SelectMany(x => x.Curves).ToList();
        var series = curves.SelectMany(x => x.Series).ToList();
        var criteria = curves.SelectMany(x => x.Criteria).ToList();
        var limits = snapshot.Recipes.SelectMany(x => x.Limits).ToList();
        var heartbeats = snapshot.PlcConnections.Where(x => x.Heartbeat is not null).Select(x => x.Heartbeat!).ToList();

        // Clear dependent tables in FK order. The caller wraps this and the new rollback/publish revision
        // in one config + audit transaction, so any failed insert restores the prior live state.
        await _db.CurveCriteria.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await _db.CurveSeries.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await _db.Curves.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await _db.RecipeLimits.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await _db.StationAlarms.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await _db.Tags.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await _db.ProductPositions.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await _db.Stations.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await _db.Heartbeats.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await _db.PlcConnections.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await _db.Recipes.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await _db.SystemSettings.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        _db.ChangeTracker.Clear();

        _db.PlcConnections.AddRange(snapshot.PlcConnections.Select(x =>
        {
            x.Stations = [];
            x.Heartbeat = null;
            return x;
        }));
        _db.Stations.AddRange(snapshot.Stations.Select(x =>
        {
            x.PlcConnection = null;
            x.Positions = [];
            x.Tags = [];
            x.Alarms = [];
            x.Curves = [];
            return x;
        }));
        _db.ProductPositions.AddRange(positions.Select(x =>
        {
            x.Station = null;
            return x;
        }));
        _db.Tags.AddRange(tags.Select(x =>
        {
            x.Station = null;
            return x;
        }));
        _db.StationAlarms.AddRange(alarms.Select(x =>
        {
            x.Station = null;
            x.TagDefinition = null;
            return x;
        }));
        _db.Curves.AddRange(curves.Select(x =>
        {
            x.Station = null;
            x.Series = [];
            x.Criteria = [];
            return x;
        }));
        _db.CurveSeries.AddRange(series.Select(x =>
        {
            x.CurveDefinition = null;
            return x;
        }));
        _db.CurveCriteria.AddRange(criteria.Select(x =>
        {
            x.CurveDefinition = null;
            return x;
        }));
        _db.Recipes.AddRange(snapshot.Recipes.Select(x =>
        {
            x.Limits = [];
            return x;
        }));
        _db.RecipeLimits.AddRange(limits.Select(x =>
        {
            x.Recipe = null;
            return x;
        }));
        _db.Heartbeats.AddRange(heartbeats.Select(x =>
        {
            x.PlcConnection = null;
            return x;
        }));
        snapshot.Settings.ActiveRecipeId = snapshot.Settings.ActiveRecipeId is { } activeId
            && snapshot.Recipes.Any(x => x.Id == activeId && x.Enabled) ? activeId : null;
        _db.SystemSettings.Add(snapshot.Settings);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>校验当前配置版本号仍为调用方读取时的版本；不一致直接拒绝覆盖。</summary>
    public async Task EnsureCurrentVersionAsync(int expectedVersion, CancellationToken cancellationToken = default)
    {
        var current = await _db.ConfigVersions.AsNoTracking()
            .Select(x => (int?)x.Version)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? 0;
        if (current != expectedVersion)
        {
            var details = await BuildConflictDetailsAsync(current, cancellationToken).ConfigureAwait(false);
            throw new ConfigurationConcurrencyException(expectedVersion, current, details);
        }
    }

    private async Task<IReadOnlyList<string>> BuildConflictDetailsAsync(
        int currentVersion,
        CancellationToken cancellationToken)
    {
        var latest = await _db.ConfigurationRevisions.AsNoTracking()
            .Where(x => x.ConfigVersion == currentVersion
                        && x.Status != ConfigurationVersionState.Draft
                        && x.Status != ConfigurationVersionState.Validated)
            .OrderByDescending(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (latest is null)
        {
            return [];
        }

        var details = new List<string>
        {
            $"最新已发布版本 v{latest.ConfigVersion} 由 {latest.UserName} 于 {latest.PublishedAt:yyyy-MM-dd HH:mm:ss} 提交（{latest.Reason}）"
        };
        if (!string.IsNullOrWhiteSpace(latest.DiffJson))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(latest.DiffJson);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var item in doc.RootElement.EnumerateArray().Take(5))
                    {
                        var path = item.TryGetProperty("path", out var p) ? p.GetString() : null;
                        var before = item.TryGetProperty("before", out var b) ? b.GetString() : null;
                        var after = item.TryGetProperty("after", out var a) ? a.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(path))
                        {
                            details.Add($"{path}: {before ?? "—"} → {after ?? "—"}");
                        }
                    }
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // 旧修订可能没有标准差异 JSON，保留版本与提交人信息即可。
            }
        }

        return details;
    }

    public Task<IReadOnlyList<string>> ValidateSnapshotAsync(AppConfigurationSnapshot snapshot, CancellationToken cancellationToken = default)
        => Task.FromResult(ConfigurationSnapshotValidator.Validate(snapshot));

    public Task<IReadOnlyList<ActiveSessionSummary>> GetActiveSessionSummariesAsync(CancellationToken cancellationToken = default)
        => ReadListAsync(db => LoadActiveSessionSummariesAsync(db, cancellationToken), cancellationToken);

    private static async Task<List<ActiveSessionSummary>> LoadActiveSessionSummariesAsync(
        ConfigDbContext db,
        CancellationToken cancellationToken)
    {
        var rows = await db.ActiveSessions.AsNoTracking()
            .OrderBy(x => x.StartTime)
            .Select(x => new ActiveSessionSummary(
                x.PalletCode,
                x.SerialNo,
                x.LastStationCode,
                x.RecipeCode,
                x.StartTime,
                x.RecipeSnapshot != null && x.RecipeSnapshot != ""))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows;
    }

    public async Task<ConfigurationVersionSnapshot?> GetVersionSnapshotAsync(long revisionId, CancellationToken cancellationToken = default)
    {
        var revision = await ReadAsync(
            db => db.ConfigurationRevisions.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == revisionId, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        return revision is null ? null : ToVersionSnapshot(revision);
    }

    public async Task<ConfigurationVersionSnapshot?> GetVersionSnapshotByConfigVersionAsync(int configVersion, CancellationToken cancellationToken = default)
    {
        var revision = await ReadAsync(
            db => db.ConfigurationRevisions.AsNoTracking()
                .Where(x => x.ConfigVersion == configVersion
                            && x.Status != ConfigurationVersionState.Draft
                            && x.Status != ConfigurationVersionState.Validated)
                .OrderByDescending(x => x.Id)
                .FirstOrDefaultAsync(cancellationToken),
            cancellationToken).ConfigureAwait(false);
        return revision is null ? null : ToVersionSnapshot(revision);
    }

    public async Task<ConfigurationVersionSnapshot> CreateDraftRevisionAsync(
        CreateConfigurationDraftCommand command,
        CancellationToken cancellationToken = default)
    {
        var actor = RequiredVersionActor(command.Actor);
        var reason = NormalizeReason(command.Reason);
        return await InTransactionAsync(async token =>
        {
            var currentVersion = await _db.ConfigVersions.AsNoTracking()
                .Select(x => (int?)x.Version)
                .FirstOrDefaultAsync(token).ConfigureAwait(false) ?? 0;
            if (command.BaseVersion != currentVersion)
            {
                throw new ConfigurationConcurrencyException(command.BaseVersion, currentVersion);
            }

            var snapshot = DeserializeSnapshot(command.SnapshotJson, null);
            var validationErrors = ConfigurationSnapshotValidator.Validate(snapshot);
            var latest = await _db.ConfigurationRevisions
                .Where(x => x.Status != ConfigurationVersionState.Draft && x.Status != ConfigurationVersionState.Validated)
                .OrderByDescending(x => x.Id)
                .FirstOrDefaultAsync(token).ConfigureAwait(false);
            var now = DateTime.Now;
            var revision = new ConfigurationRevision
            {
                ConfigVersion = 0,
                BaseVersion = currentVersion,
                CreatedAt = now,
                PublishedAt = null,
                UserName = actor,
                Reason = reason,
                Action = string.IsNullOrWhiteSpace(command.Action) ? "UpdateConfiguration" : command.Action.Trim(),
                EntityType = string.IsNullOrWhiteSpace(command.EntityType) ? "Configuration" : command.EntityType.Trim(),
                EntityKey = command.EntityKey,
                ValidationResult = validationErrors.Count == 0
                    ? "Pending validation: structure and settings checks passed"
                    : $"Pending validation: {string.Join("；", validationErrors)}",
                Status = ConfigurationVersionState.Draft,
                ContentHash = string.IsNullOrWhiteSpace(command.ContentHash)
                    ? ConfigurationSnapshotComponents.Build(snapshot).ContentHash
                    : command.ContentHash,
                ParentRevisionId = latest?.Id,
                SnapshotJson = command.SnapshotJson,
                ComponentsJson = string.IsNullOrWhiteSpace(command.ComponentsJson)
                    ? ConfigurationSnapshotJson.Serialize(ConfigurationSnapshotComponents.Build(snapshot))
                    : command.ComponentsJson,
                ImpactScopeJson = command.ImpactScopeJson,
                DiffJson = command.DiffJson
            };
            _db.ConfigurationRevisions.Add(revision);
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            WriteConfigurationAudit(
                actor,
                "CreateConfigurationDraft",
                "ConfigurationVersion",
                revision.Id.ToString(CultureInfo.InvariantCulture),
                null,
                $"status={revision.Status}; baseVersion=v{currentVersion}; contentHash={revision.ContentHash}");
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return ToVersionSnapshot(revision, snapshot);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConfigurationVersionSnapshot> ValidateDraftRevisionAsync(
        ValidateConfigurationDraftCommand command,
        CancellationToken cancellationToken = default)
    {
        var actor = RequiredVersionActor(command.Actor);
        var reason = NormalizeReason(command.Reason);
        return await InTransactionAsync(async token =>
        {
            var revision = await _db.ConfigurationRevisions
                .FirstOrDefaultAsync(x => x.Id == command.DraftId, token).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"配置草稿 #{command.DraftId} 不存在");
            var snapshot = DeserializeSnapshot(revision.SnapshotJson, revision.Id);
            var errors = ConfigurationSnapshotValidator.Validate(snapshot);
            if (errors.Count > 0)
            {
                throw new InvalidOperationException($"配置草稿 #{revision.Id} 校验失败：{string.Join("；", errors)}");
            }

            var now = DateTime.Now;
            var transition = TransitionConfigurationVersion(
                revision, ConfigurationVersionTransitions.TriggerValidate, actor, now, reason);
            revision.ValidationResult = "Passed: full snapshot, relational, address, quality-rule and settings validation";
            var bundle = ConfigurationSnapshotComponents.Build(snapshot);
            // 重新校验时按当前快照重新计算摘要，确保校验后内容若再被修改能通过摘要识别出来。
            revision.ContentHash = bundle.ContentHash;
            revision.ComponentsJson = ConfigurationSnapshotJson.Serialize(bundle);
            WriteConfigurationAudit(
                actor,
                "ValidateConfigurationDraft",
                "ConfigurationVersion",
                revision.Id.ToString(CultureInfo.InvariantCulture),
                ConfigurationVersionState.Draft.ToString(),
                transition.ToAuditJson());
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return ToVersionSnapshot(revision, snapshot);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConfigurationVersionSnapshot> PublishDraftRevisionAsync(
        PublishConfigurationDraftCommand command,
        CancellationToken cancellationToken = default)
    {
        var actor = RequiredVersionActor(command.Actor);
        if (string.IsNullOrWhiteSpace(command.Reason))
        {
            throw new InvalidOperationException("发布配置版本必须填写变更原因。");
        }

        var reason = command.Reason.Trim();
        return await InTransactionAsync(async token =>
        {
            await EnsureCurrentVersionAsync(command.ExpectedVersion, token).ConfigureAwait(false);
            var revision = await _db.ConfigurationRevisions
                .FirstOrDefaultAsync(x => x.Id == command.DraftId, token).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"配置草稿 #{command.DraftId} 不存在");
            if (revision.BaseVersion is { } baseVersion && baseVersion != command.ExpectedVersion)
            {
                var details = await BuildConflictDetailsAsync(command.ExpectedVersion, token).ConfigureAwait(false);
                throw new ConfigurationConcurrencyException(baseVersion, command.ExpectedVersion, details);
            }

            if (revision.Status != ConfigurationVersionState.Validated)
            {
                // 让状态机给出统一的非法流转提示（Draft 需先校验；Published/Deprecated 不能再发布）。
                _ = TransitionConfigurationVersion(
                    revision, ConfigurationVersionTransitions.TriggerPublish, actor, DateTime.Now, reason);
            }

            var snapshot = DeserializeSnapshot(revision.SnapshotJson, revision.Id);
            var errors = ConfigurationSnapshotValidator.Validate(snapshot);
            if (errors.Count > 0)
            {
                throw new InvalidOperationException($"配置草稿 #{revision.Id} 校验失败：{string.Join("；", errors)}");
            }

            var currentBundle = ConfigurationSnapshotComponents.Build(snapshot);
            if (!string.IsNullOrWhiteSpace(revision.ContentHash)
                && !string.Equals(revision.ContentHash, currentBundle.ContentHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"配置草稿 #{revision.Id} 内容摘要已变化（校验时 {revision.ContentHash}，当前 {currentBundle.ContentHash}），" +
                    "审批后内容已被修改，请重新校验并重新审核。");
            }

            var settings = await _db.SystemSettings.AsNoTracking()
                .FirstOrDefaultAsync(token).ConfigureAwait(false);
            if (settings?.CollectEnabled == true)
            {
                throw new InvalidOperationException("发布完整配置版本前必须先停用采集（CollectEnabled=false），避免替换配置时仍有采集进行。");
            }

            var now = DateTime.Now;
            _ = TransitionConfigurationVersion(
                revision, ConfigurationVersionTransitions.TriggerPublish, actor, now, reason);

            await ReplaceConfigurationGraphAsync(snapshot, token).ConfigureAwait(false);
            await BumpVersionAsync(token).ConfigureAwait(false);
            var newVersion = await _db.ConfigVersions.AsNoTracking()
                .Select(x => x.Version)
                .FirstOrDefaultAsync(token).ConfigureAwait(false);

            // ReplaceConfigurationGraphAsync 清空了跟踪器；重新读取草稿与旧版本实体。
            var trackedDraft = await _db.ConfigurationRevisions
                .FirstOrDefaultAsync(x => x.Id == command.DraftId, token).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"配置草稿 #{command.DraftId} 不存在");
            trackedDraft.Status = ConfigurationVersionState.Published;
            trackedDraft.ConfigVersion = newVersion;
            trackedDraft.BaseVersion ??= command.ExpectedVersion;
            trackedDraft.PublishedAt = now;
            trackedDraft.UserName = actor;
            trackedDraft.Reason = reason;
            trackedDraft.RolloutStage = ConfigurationRolloutStage.Full;
            trackedDraft.SourceDraftId ??= trackedDraft.Id;
            trackedDraft.VerificationStatus = ConfigurationVerificationStatus.Pending;
            trackedDraft.VerificationSummaryJson = null;
            trackedDraft.VerifiedAt = null;
            trackedDraft.RollbackRecommendationJson = null;
            trackedDraft.ValidationResult = "Passed: full snapshot, relational, address, quality-rule and settings validation";
            var bundle = ConfigurationSnapshotComponents.Build(snapshot);
            trackedDraft.ComponentsJson ??= ConfigurationSnapshotJson.Serialize(bundle);
            trackedDraft.ContentHash = string.IsNullOrWhiteSpace(trackedDraft.ContentHash)
                ? bundle.ContentHash
                : trackedDraft.ContentHash;

            var previousPublished = await _db.ConfigurationRevisions
                .Where(x => x.Id != trackedDraft.Id && x.Status == ConfigurationVersionState.Published)
                .ToListAsync(token).ConfigureAwait(false);
            foreach (var previous in previousPublished)
            {
                TransitionConfigurationVersion(
                    previous,
                    ConfigurationVersionTransitions.TriggerDeprecate,
                    actor,
                    now,
                    $"被配置版本 v{newVersion} 取代");
            }

            WriteConfigurationAudit(
                actor,
                "PublishConfigurationDraft",
                "ConfigurationVersion",
                trackedDraft.Id.ToString(CultureInfo.InvariantCulture),
                "Draft→Validated→Published",
                $"configVersion=v{newVersion}; baseVersion=v{command.ExpectedVersion}; contentHash={trackedDraft.ContentHash}; reason={reason}");
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return ToVersionSnapshot(trackedDraft, snapshot);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConfigurationVersionSnapshot> PublishPilotDraftRevisionAsync(
        PublishPilotConfigurationDraftCommand command,
        CancellationToken cancellationToken = default)
    {
        var actor = RequiredVersionActor(command.Actor);
        if (string.IsNullOrWhiteSpace(command.Reason))
        {
            throw new InvalidOperationException("小范围工站试运行发布必须填写变更原因。");
        }

        var pilotCodes = (command.PilotStationCodes ?? [])
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (pilotCodes.Count == 0)
        {
            throw new InvalidOperationException("小范围工站试运行必须至少选择一个试点工站。");
        }

        var reason = command.Reason.Trim();
        return await InTransactionAsync(async token =>
        {
            await EnsureCurrentVersionAsync(command.ExpectedVersion, token).ConfigureAwait(false);
            var draft = await _db.ConfigurationRevisions
                .FirstOrDefaultAsync(x => x.Id == command.DraftId, token).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"配置草稿 #{command.DraftId} 不存在");
            if (draft.BaseVersion is { } baseVersion && baseVersion != command.ExpectedVersion)
            {
                var details = await BuildConflictDetailsAsync(command.ExpectedVersion, token).ConfigureAwait(false);
                throw new ConfigurationConcurrencyException(baseVersion, command.ExpectedVersion, details);
            }

            if (draft.Status != ConfigurationVersionState.Validated)
            {
                throw new InvalidOperationException($"草稿 #{command.DraftId} 当前状态为 {draft.Status}，必须先通过校验才能发起小范围试运行。");
            }

            var draftSnapshot = DeserializeSnapshot(draft.SnapshotJson, draft.Id);
            var draftErrors = ConfigurationSnapshotValidator.Validate(draftSnapshot);
            if (draftErrors.Count > 0)
            {
                throw new InvalidOperationException($"配置草稿 #{draft.Id} 校验失败：{string.Join("；", draftErrors)}");
            }

            var draftBundle = ConfigurationSnapshotComponents.Build(draftSnapshot);
            if (!string.IsNullOrWhiteSpace(draft.ContentHash)
                && !string.Equals(draft.ContentHash, draftBundle.ContentHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"配置草稿 #{draft.Id} 内容摘要已变化（校验时 {draft.ContentHash}，当前 {draftBundle.ContentHash}），请重新校验并审核。");
            }

            var settings = await _db.SystemSettings.AsNoTracking()
                .FirstOrDefaultAsync(token).ConfigureAwait(false);
            if (settings?.CollectEnabled == true)
            {
                throw new InvalidOperationException("试运行发布配置前必须先停用采集（CollectEnabled=false），避免替换配置时仍有采集进行。");
            }

            var currentSnapshot = await LoadSnapshotAsync(_db, command.ExpectedVersion, token).ConfigureAwait(false);
            var mergedSnapshot = MergePilotStations(currentSnapshot, draftSnapshot, pilotCodes);
            var mergedErrors = ConfigurationSnapshotValidator.Validate(mergedSnapshot);
            if (mergedErrors.Count > 0)
            {
                throw new InvalidOperationException($"试点合并配置校验失败：{string.Join("；", mergedErrors)}");
            }

            ValidateRevisionSnapshot(draft.Id, mergedSnapshot);

            var latestPublished = await _db.ConfigurationRevisions
                .AsNoTracking()
                .Where(x => x.Status != ConfigurationVersionState.Draft && x.Status != ConfigurationVersionState.Validated)
                .OrderByDescending(x => x.Id)
                .FirstOrDefaultAsync(token).ConfigureAwait(false);

            await ReplaceConfigurationGraphAsync(mergedSnapshot, token).ConfigureAwait(false);
            await BumpVersionAsync(token).ConfigureAwait(false);
            var newVersion = await _db.ConfigVersions.AsNoTracking()
                .Select(x => x.Version)
                .FirstOrDefaultAsync(token).ConfigureAwait(false);

            var now = DateTime.Now;
            var mergedBundle = ConfigurationSnapshotComponents.Build(mergedSnapshot);
            var mergedJson = JsonSerializer.Serialize(mergedSnapshot, RevisionJsonOptions);
            var activeSessions = await LoadActiveSessionSummariesAsync(_db, token).ConfigureAwait(false);
            var impact = ConfigurationDiffEngine.ComputeImpact(currentSnapshot, mergedSnapshot, activeSessions);

            var pilotRevision = new ConfigurationRevision
            {
                ConfigVersion = newVersion,
                BaseVersion = command.ExpectedVersion,
                CreatedAt = now,
                PublishedAt = now,
                UserName = actor,
                Reason = $"[试运行: {string.Join(",", pilotCodes)}] {reason}",
                Action = "PublishPilotConfigurationDraft",
                EntityType = "ConfigurationVersion",
                EntityKey = command.DraftId.ToString(CultureInfo.InvariantCulture),
                ValidationResult = $"Passed: pilot merge ({string.Join(",", pilotCodes)}) snapshot, relational and address validation",
                Status = ConfigurationVersionState.Published,
                RolloutStage = ConfigurationRolloutStage.Pilot,
                SourceDraftId = command.DraftId,
                PilotStationsJson = JsonSerializer.Serialize(pilotCodes, RevisionJsonOptions),
                VerificationStatus = ConfigurationVerificationStatus.Pending,
                ContentHash = mergedBundle.ContentHash,
                ParentRevisionId = latestPublished?.Id,
                SnapshotJson = mergedJson,
                ComponentsJson = ConfigurationSnapshotJson.Serialize(mergedBundle),
                ImpactScopeJson = ConfigurationSnapshotJson.Serialize(impact),
                DiffJson = ConfigurationRevisionDiff.Build(latestPublished?.SnapshotJson, mergedJson, latestPublished?.Id)
            };
            var previousPublished = await _db.ConfigurationRevisions
                .Where(x => x.Status == ConfigurationVersionState.Published)
                .ToListAsync(token).ConfigureAwait(false);
            foreach (var previous in previousPublished)
            {
                TransitionConfigurationVersion(
                    previous,
                    ConfigurationVersionTransitions.TriggerDeprecate,
                    actor,
                    now,
                    $"被试点试运行版本 v{newVersion}（工站：{string.Join(",", pilotCodes)}）取代");
            }

            _db.ConfigurationRevisions.Add(pilotRevision);
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            WriteConfigurationAudit(
                actor,
                "PublishPilotConfigurationDraft",
                "ConfigurationVersion",
                pilotRevision.Id.ToString(CultureInfo.InvariantCulture),
                $"Draft #{command.DraftId}",
                $"configVersion=v{newVersion}; pilotStations={string.Join(",", pilotCodes)}; contentHash={pilotRevision.ContentHash}; reason={reason}");
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return ToVersionSnapshot(pilotRevision, mergedSnapshot);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConfigurationVersionSnapshot> UpdateRevisionVerificationAsync(
        UpdateConfigurationVerificationCommand command,
        CancellationToken cancellationToken = default)
    {
        return await InTransactionAsync(async token =>
        {
            var revision = await _db.ConfigurationRevisions
                .FirstOrDefaultAsync(x => x.Id == command.RevisionId, token).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"配置修订 #{command.RevisionId} 不存在");

            var previousStatus = revision.VerificationStatus;
            revision.VerificationStatus = command.Status;
            revision.VerificationSummaryJson = command.VerificationSummaryJson;
            revision.VerifiedAt = command.VerifiedAt;
            revision.RollbackRecommendationJson = command.RollbackRecommendationJson;

            WriteConfigurationAudit(
                "system",
                "VerifyConfigurationRevision",
                "ConfigurationVersion",
                revision.Id.ToString(CultureInfo.InvariantCulture),
                previousStatus.ToString(),
                $"verificationStatus={command.Status}; hasRollbackAdvice={!string.IsNullOrWhiteSpace(command.RollbackRecommendationJson)}");
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return ToVersionSnapshot(revision);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static AppConfigurationSnapshot MergePilotStations(
        AppConfigurationSnapshot current,
        AppConfigurationSnapshot draft,
        IReadOnlyList<string> pilotCodes)
    {
        var merged = ConfigurationCandidateFactory.Clone(current);
        var clonedDraft = ConfigurationCandidateFactory.Clone(draft);
        var pilotSet = new HashSet<string>(pilotCodes, StringComparer.OrdinalIgnoreCase);

        var stations = merged.Stations.Where(s => !pilotSet.Contains(s.Code)).ToList();
        var pilotDraftStations = clonedDraft.Stations
            .Where(s => pilotSet.Contains(s.Code))
            .ToList();

        // 确保试点工站引用的 PLC 连接存在于合并快照中。
        var plcs = merged.PlcConnections.ToList();
        foreach (var pilotStation in pilotDraftStations)
        {
            if (plcs.All(p => p.Id != pilotStation.PlcConnectionId))
            {
                var draftPlc = clonedDraft.PlcConnections.FirstOrDefault(p => p.Id == pilotStation.PlcConnectionId);
                if (draftPlc is not null)
                {
                    plcs.Add(draftPlc);
                }
            }

            stations.Add(pilotStation);
        }

        // 同步试点工站点位关联的配方覆盖限值。
        var pilotTagIds = pilotDraftStations.SelectMany(s => s.Tags).Select(t => t.Id).ToHashSet();
        var currentPilotTagIds = current.Stations
            .Where(s => pilotSet.Contains(s.Code))
            .SelectMany(s => s.Tags)
            .Select(t => t.Id)
            .ToHashSet();
        var affectedTagIds = pilotTagIds.Union(currentPilotTagIds).ToHashSet();

        var recipes = merged.Recipes.Select(copy =>
        {
            var draftRecipe = clonedDraft.Recipes.FirstOrDefault(dr =>
                dr.Id == copy.Id || string.Equals(dr.Code, copy.Code, StringComparison.OrdinalIgnoreCase));
            var preservedLimits = copy.Limits.Where(l => !affectedTagIds.Contains(l.TagId)).ToList();
            if (draftRecipe is not null)
            {
                preservedLimits.AddRange(draftRecipe.Limits.Where(l => pilotTagIds.Contains(l.TagId)));
            }

            copy.Limits = preservedLimits;
            return copy;
        }).ToList();

        return new AppConfigurationSnapshot
        {
            Version = merged.Version,
            ConfigurationRevisionId = merged.ConfigurationRevisionId,
            PlcConnections = plcs,
            Stations = stations,
            Recipes = recipes,
            Settings = merged.Settings
        };
    }

    public async Task<ConfigurationVersionSnapshot> DeprecateVersionAsync(
        DeprecateConfigurationVersionCommand command,
        CancellationToken cancellationToken = default)
    {
        var actor = RequiredVersionActor(command.Actor);
        if (string.IsNullOrWhiteSpace(command.Reason))
        {
            throw new InvalidOperationException("废弃配置版本必须填写原因。");
        }

        var reason = command.Reason.Trim();
        return await InTransactionAsync(async token =>
        {
            var revision = await _db.ConfigurationRevisions
                .FirstOrDefaultAsync(x => x.Id == command.RevisionId, token).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"配置版本 #{command.RevisionId} 不存在");
            var previousState = revision.Status;
            var transition = TransitionConfigurationVersion(
                revision, ConfigurationVersionTransitions.TriggerDeprecate, actor, DateTime.Now, reason);
            WriteConfigurationAudit(
                actor,
                "DeprecateConfigurationVersion",
                "ConfigurationVersion",
                revision.Id.ToString(CultureInfo.InvariantCulture),
                previousState.ToString(),
                $"{transition.ToAuditJson()}; reason={reason}");
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return ToVersionSnapshot(revision);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static string RequiredVersionActor(string? actor)
    {
        var value = actor?.Trim() ?? "";
        if (value.Length == 0)
        {
            throw new InvalidOperationException("配置版本操作必须记录操作人。");
        }

        return value;
    }

    private static string NormalizeReason(string? reason)
        => string.IsNullOrWhiteSpace(reason) ? "未提供原因" : reason.Trim();

    private static StateTransitionRecord<ConfigurationVersionState> TransitionConfigurationVersion(
        ConfigurationRevision revision,
        string trigger,
        string actor,
        DateTime now,
        string reason)
    {
        var context = new StateTransitionContext
        {
            Actor = actor,
            OccurredAtUtc = new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Local)).ToUniversalTime(),
            Reason = reason,
            Source = "ConfigRepository",
            Trace = TraceId.New()
        };
        var transition = ConfigurationVersionTransitions.Transition(
            revision.Status,
            trigger,
            context,
            revision.Id > 0 ? revision.Id.ToString(CultureInfo.InvariantCulture) : null);
        revision.Status = transition.To;
        return transition;
    }

    private void WriteConfigurationAudit(
        string actor,
        string action,
        string entityType,
        string? entityKey,
        string? oldValue,
        string? newValue)
    {
        _db.AuditLogs.Add(new AuditLog
        {
            Time = DateTime.Now,
            UserName = actor,
            Action = action,
            EntityType = entityType,
            EntityKey = entityKey,
            OldValue = oldValue,
            NewValue = newValue,
            Outcome = "Success",
            Source = "ConfigRepository",
            CorrelationId = Guid.NewGuid().ToString("N")
        });
    }

    private static AppConfigurationSnapshot DeserializeSnapshot(string? snapshotJson, long? revisionId)
    {
        if (string.IsNullOrWhiteSpace(snapshotJson))
        {
            throw new InvalidDataException(revisionId is { } id ? $"配置修订 {id} 缺少完整快照" : "配置快照 JSON 为空");
        }

        try
        {
            return JsonSerializer.Deserialize<AppConfigurationSnapshot>(snapshotJson, RevisionJsonOptions)
                   ?? throw new InvalidDataException(revisionId is { } id ? $"配置修订 {id} 的完整快照无效" : "配置快照 JSON 无效");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(revisionId is { } id ? $"配置修订 {id} 的完整快照无法解析：{ex.Message}" : $"配置快照无法解析：{ex.Message}", ex);
        }
    }

    private static ConfigurationVersionSnapshot ToVersionSnapshot(
        ConfigurationRevision revision,
        AppConfigurationSnapshot? fullSnapshot = null)
    {
        var snapshot = fullSnapshot ?? DeserializeSnapshot(revision.SnapshotJson, revision.Id);
        var components = ConfigurationSnapshotComponents.FromJson(revision.ComponentsJson, snapshot);
        var impact = NormalizeImpact(ConfigurationSnapshotJson.Deserialize<ConfigurationImpactScope>(revision.ImpactScopeJson));
        var contentHash = string.IsNullOrWhiteSpace(revision.ContentHash) ? components.ContentHash : revision.ContentHash;
        var pilotStations = string.IsNullOrWhiteSpace(revision.PilotStationsJson)
            ? null
            : ConfigurationSnapshotJson.Deserialize<List<string>>(revision.PilotStationsJson);
        var verificationResult = string.IsNullOrWhiteSpace(revision.VerificationSummaryJson)
            ? null
            : ConfigurationSnapshotJson.Deserialize<ConfigurationVerificationResult>(revision.VerificationSummaryJson);
        var rollbackRecommendation = string.IsNullOrWhiteSpace(revision.RollbackRecommendationJson)
            ? null
            : ConfigurationSnapshotJson.Deserialize<ConfigurationRollbackRecommendation>(revision.RollbackRecommendationJson);
        return new ConfigurationVersionSnapshot(
            revision.Id,
            revision.ConfigVersion,
            revision.BaseVersion,
            revision.Status,
            revision.UserName,
            revision.Reason,
            revision.Action,
            revision.EntityType,
            revision.EntityKey,
            revision.CreatedAt,
            revision.PublishedAt,
            contentHash,
            revision.ValidationResult,
            revision.ParentRevisionId,
            revision.DiffJson,
            components,
            impact,
            snapshot,
            revision.RolloutStage,
            revision.SourceDraftId,
            pilotStations,
            revision.VerificationStatus,
            verificationResult,
            rollbackRecommendation);
    }

    private static ConfigurationImpactScope NormalizeImpact(ConfigurationImpactScope? impact)
        => impact is null
            ? ConfigurationImpactScope.Empty
            : impact with
            {
                AffectedStations = impact.AffectedStations ?? [],
                AffectedRecipes = impact.AffectedRecipes ?? [],
                AffectedJudgmentRules = impact.AffectedJudgmentRules ?? [],
                CollectionStopReasons = impact.CollectionStopReasons ?? [],
                ActivePallets = impact.ActivePallets ?? [],
                Notes = impact.Notes ?? []
            };

    private static void ValidateRevisionSnapshot(long revisionId, AppConfigurationSnapshot snapshot)
    {
        var plcs = snapshot.PlcConnections ?? throw new InvalidDataException($"配置修订 {revisionId} 缺少 PLC 列表");
        var stations = snapshot.Stations ?? throw new InvalidDataException($"配置修订 {revisionId} 缺少工站列表");
        var recipes = snapshot.Recipes ?? throw new InvalidDataException($"配置修订 {revisionId} 缺少型号列表");
        EnsureUnique(plcs.Select(x => x.Id), "PLC", revisionId);
        EnsureUnique(stations.Select(x => x.Id), "工站", revisionId);
        EnsureUnique(recipes.Select(x => x.Id), "型号", revisionId);
        EnsureUnique(plcs.Select(x => x.Name.Trim().ToUpperInvariant()), "PLC名称", revisionId);
        EnsureUnique(stations.Select(x => x.Code.Trim().ToUpperInvariant()), "工站编码", revisionId);
        EnsureUnique(recipes.Select(x => x.Code.Trim().ToUpperInvariant()), "型号编码", revisionId);

        var plcById = plcs.ToDictionary(x => x.Id);
        var tagIds = stations.SelectMany(x => x.Tags).Select(x => x.Id).ToHashSet();
        foreach (var station in stations)
        {
            if (!plcById.TryGetValue(station.PlcConnectionId, out var plc))
                throw new InvalidDataException($"修订 {revisionId} 的工站 {station.Code} 引用不存在的 PLC {station.PlcConnectionId}");
            if (StationConfigLimits.TriggerValueError(station.TriggerValue) is { } triggerError)
                throw new InvalidDataException($"修订 {revisionId} 的工站 {station.Code}：{triggerError}");
            if (StationConfigLimits.PalletCodeLengthError(station.PalletCodeLength) is { } lengthError)
                throw new InvalidDataException($"修订 {revisionId} 的工站 {station.Code}：{lengthError}");
            ValidateAddress(plc.Brand, station.TriggerAddress, $"工站 {station.Code} 触发地址", revisionId);
            ValidateAddress(plc.Brand, station.PalletCodeAddress, $"工站 {station.Code} 托盘码地址", revisionId);
            if (!string.IsNullOrWhiteSpace(station.DeviceStateAddress))
            {
                ValidateAddress(plc.Brand, station.DeviceStateAddress, $"工站 {station.Code} 设备状态地址", revisionId);
            }

            if (StationDeviceStateMap.Validate(station.DeviceStateMapJson) is { } mapError)
            {
                throw new InvalidDataException($"修订 {revisionId} 的工站 {station.Code}：{mapError}");
            }
            EnsureUnique(station.Tags.Select(x => x.Id), $"工站 {station.Code} 点位", revisionId);
            EnsureUnique(station.Alarms.Select(x => x.Id), $"工站 {station.Code} 报警", revisionId);
            EnsureUnique(station.Curves.Select(x => x.Id), $"工站 {station.Code} 曲线", revisionId);
            EnsureUnique(station.Positions.Select(x => x.Id), $"工站 {station.Code} 产品位置", revisionId);
            if (station.Positions.Any(x => x.StationId != station.Id))
                throw new InvalidDataException($"修订 {revisionId} 的工站 {station.Code} 产品位置外键无效");
            foreach (var tag in station.Tags)
            {
                if (tag.StationId != station.Id)
                    throw new InvalidDataException($"修订 {revisionId} 的点位 {tag.Name} 外键与所属工站不一致");
                if (tag.Source == TagDataSource.Plc)
                    ValidateAddress(plc.Brand, tag.Address, $"点位 {station.Code}/{tag.Name}", revisionId);
            }
            foreach (var alarm in station.Alarms)
            {
                if (alarm.StationId != station.Id)
                    throw new InvalidDataException($"修订 {revisionId} 的报警 {alarm.Name} 外键与所属工站不一致");
                if (!string.IsNullOrWhiteSpace(alarm.PlcAddress)
                    && !PlcAddressValidator.TryValidateBitOrWord(plc.Brand, alarm.PlcAddress, out _, out var alarmAddrError))
                {
                    throw new InvalidDataException($"配置修订 {revisionId} 的工站 {station.Code} 报警 {alarm.Name} 地址无效：{alarmAddrError}");
                }

                if (alarm.TagDefinitionId is { } alarmTagId && !tagIds.Contains(alarmTagId))
                    throw new InvalidDataException($"修订 {revisionId} 的报警 {alarm.Name} 引用了不存在的点位");
            }
            foreach (var curve in station.Curves)
            {
                if (curve.StationId != station.Id)
                    throw new InvalidDataException($"修订 {revisionId} 的曲线 {curve.Code} 工站外键无效");
                if (StationConfigLimits.PointCountError(curve.PointCount) is { } pointError)
                    throw new InvalidDataException($"修订 {revisionId} 的曲线 {curve.Code} 外键或点数无效：{pointError}");
                EnsureUnique(curve.Series.Select(x => x.Id), $"曲线 {curve.Code} 序列", revisionId);
                EnsureUnique(curve.Criteria.Select(x => x.Id), $"曲线 {curve.Code} 判据", revisionId);
                foreach (var series in curve.Series)
                {
                    if (series.CurveDefinitionId != curve.Id)
                        throw new InvalidDataException($"修订 {revisionId} 的曲线序列 {series.Name} 外键无效");
                    ValidateAddress(plc.Brand, series.StartAddress, $"曲线 {curve.Code}/{series.Name}", revisionId);
                }
                if (curve.Criteria.Any(x => x.CurveDefinitionId != curve.Id))
                    throw new InvalidDataException($"修订 {revisionId} 的曲线 {curve.Code} 判据外键无效");
            }
        }

        foreach (var recipe in recipes)
        {
            EnsureUnique(recipe.Limits.Select(x => x.Id), $"型号 {recipe.Code} 限值", revisionId);
            EnsureUnique(recipe.Limits.Select(x => x.TagId), $"型号 {recipe.Code} 点位限值", revisionId);
            if (recipe.Limits.Any(x => x.RecipeId != recipe.Id || !tagIds.Contains(x.TagId)))
                throw new InvalidDataException($"修订 {revisionId} 的型号 {recipe.Code} 引用了不存在的点位");
        }

        if (snapshot.Settings.ActiveRecipeId is { } activeId && !recipes.Any(x => x.Id == activeId && x.Enabled))
            throw new InvalidDataException($"修订 {revisionId} 的当前型号引用不存在或已停用");
    }

    private static void EnsureUnique<T>(IEnumerable<T> values, string subject, long revisionId)
    {
        if (values.GroupBy(x => x).Any(group => group.Count() > 1))
            throw new InvalidDataException($"配置修订 {revisionId} 存在重复的{subject} ID/值");
    }

    private static void ValidateAddress(PlcBrand brand, string? address, string subject, long revisionId)
    {
        if (PlaceholderAddress.IsPlaceholder(address))
        {
            return;
        }

        if (!PlcAddressValidator.TryValidate(brand, address, out var error))
            throw new InvalidDataException($"配置修订 {revisionId} 的{subject}无效：{error}");
    }
}
