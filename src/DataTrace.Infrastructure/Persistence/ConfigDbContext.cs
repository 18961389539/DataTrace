using DataTrace.Domain.Assets;
using DataTrace.Domain.Entities;
using DataTrace.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

public sealed class ConfigDbContext : IdentityDbContext<ApplicationUser>
{
    public ConfigDbContext(DbContextOptions<ConfigDbContext> options) : base(options)
    {
    }

    public DbSet<PlcConnection> PlcConnections => Set<PlcConnection>();
    public DbSet<Station> Stations => Set<Station>();
    public DbSet<ProductPositionDefinition> ProductPositions => Set<ProductPositionDefinition>();
    public DbSet<TagDefinition> Tags => Set<TagDefinition>();
    public DbSet<StationAlarmDefinition> StationAlarms => Set<StationAlarmDefinition>();
    public DbSet<CurveDefinition> Curves => Set<CurveDefinition>();
    public DbSet<CurveSeries> CurveSeries => Set<CurveSeries>();
    public DbSet<CurveCriterion> CurveCriteria => Set<CurveCriterion>();
    public DbSet<HeartbeatSettings> Heartbeats => Set<HeartbeatSettings>();
    public DbSet<SystemSettings> SystemSettings => Set<SystemSettings>();
    public DbSet<ActiveSessionIndex> ActiveSessions => Set<ActiveSessionIndex>();
    public DbSet<SerialCounter> SerialCounters => Set<SerialCounter>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<ConfigVersion> ConfigVersions => Set<ConfigVersion>();
    public DbSet<ConfigurationRevision> ConfigurationRevisions => Set<ConfigurationRevision>();
    public DbSet<ConfigurationReviewEntry> ConfigurationReviewEntries => Set<ConfigurationReviewEntry>();
    public DbSet<RecipeRecalculationRun> RecipeRecalculationRuns => Set<RecipeRecalculationRun>();
    public DbSet<MesOutboxItem> MesOutbox => Set<MesOutboxItem>();
    public DbSet<AlarmIncident> AlarmIncidents => Set<AlarmIncident>();
    public DbSet<AlarmIncidentTransition> AlarmIncidentTransitions => Set<AlarmIncidentTransition>();
    public DbSet<AlarmOccurrenceEvidence> AlarmOccurrenceEvidences => Set<AlarmOccurrenceEvidence>();
    public DbSet<QualityIncident> QualityIncidents => Set<QualityIncident>();
    public DbSet<QualityIncidentEvidence> QualityIncidentEvidence => Set<QualityIncidentEvidence>();
    public DbSet<QualityIncidentActivity> QualityIncidentActivities => Set<QualityIncidentActivity>();
    public DbSet<QualityIncidentAttachment> QualityIncidentAttachments => Set<QualityIncidentAttachment>();
    public DbSet<Recipe> Recipes => Set<Recipe>();
    public DbSet<RecipeLimit> RecipeLimits => Set<RecipeLimit>();
    public DbSet<WorkOrder> WorkOrders => Set<WorkOrder>();
    public DbSet<CurveBaselineVersion> CurveBaselineVersions => Set<CurveBaselineVersion>();
    public DbSet<McpAccessToken> McpAccessTokens => Set<McpAccessToken>();
    public DbSet<ProductGenealogyBinding> ProductGenealogyBindings => Set<ProductGenealogyBinding>();
    public DbSet<ProductReworkRecord> ProductReworkRecords => Set<ProductReworkRecord>();
    public DbSet<TestEquipment> TestEquipments => Set<TestEquipment>();
    public DbSet<ShiftHandoverReport> ShiftHandoverReports => Set<ShiftHandoverReport>();
    public DbSet<ShiftHandoverAnomaly> ShiftHandoverAnomalies => Set<ShiftHandoverAnomaly>();
    public DbSet<ShiftHandoverItem> ShiftHandoverItems => Set<ShiftHandoverItem>();
    public DbSet<FaultKnowledgeCase> FaultKnowledgeCases => Set<FaultKnowledgeCase>();
    public DbSet<EquipmentAsset> EquipmentAssets => Set<EquipmentAsset>();
    public DbSet<MaintenancePlan> MaintenancePlans => Set<MaintenancePlan>();
    public DbSet<MaintenanceTask> MaintenanceTasks => Set<MaintenanceTask>();
    public DbSet<RepairRecord> RepairRecords => Set<RepairRecord>();
    public DbSet<RepairAttachment> RepairAttachments => Set<RepairAttachment>();
    public DbSet<DowntimeRecord> DowntimeRecords => Set<DowntimeRecord>();
    public DbSet<SparePart> SpareParts => Set<SparePart>();
    public DbSet<SparePartUsage> SparePartUsages => Set<SparePartUsage>();
    public DbSet<CalibrationRecord> CalibrationRecords => Set<CalibrationRecord>();
    public DbSet<PlcAssetChangeHistory> PlcAssetChangeHistories => Set<PlcAssetChangeHistory>();
    public DbSet<PlannedDowntimeSchedule> PlannedDowntimeSchedules => Set<PlannedDowntimeSchedule>();
    public DbSet<DowntimeClassificationOverride> DowntimeClassificationOverrides => Set<DowntimeClassificationOverride>();
    public DbSet<DataQualityReport> DataQualityReports => Set<DataQualityReport>();
    public DbSet<DataQualityScoreEntry> DataQualityScoreEntries => Set<DataQualityScoreEntry>();
    public DbSet<DataQualityIssue> DataQualityIssues => Set<DataQualityIssue>();
    public DbSet<WebhookSubscription> WebhookSubscriptions => Set<WebhookSubscription>();
    public DbSet<WebhookDeliveryOutbox> WebhookDeliveryOutbox => Set<WebhookDeliveryOutbox>();
    public DbSet<PlcParameterChange> PlcParameterChanges => Set<PlcParameterChange>();
    public DbSet<PlcParameterCurrent> PlcParameterCurrents => Set<PlcParameterCurrent>();
    public DbSet<StationAlarmEpisode> StationAlarmEpisodes => Set<StationAlarmEpisode>();
    public DbSet<StationNgEvent> StationNgEvents => Set<StationNgEvent>();
    public DbSet<StationNgCounter> StationNgCounters => Set<StationNgCounter>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        configurationBuilder.Properties<DateTime?>().HaveConversion<NullableUtcDateTimeConverter>();
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<PlcConnection>(e =>
        {
            e.HasIndex(x => x.Name).IsUnique();
            e.HasOne(x => x.Heartbeat)
                .WithOne(x => x.PlcConnection)
                .HasForeignKey<HeartbeatSettings>(x => x.PlcConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Station>(e =>
        {
            e.HasIndex(x => x.Code).IsUnique();
            e.Property(x => x.LineName).HasMaxLength(64);
            e.Property(x => x.DeviceStateMapJson).IsRequired();
            e.Property(x => x.HeartbeatAddress).IsRequired();
            e.HasOne(x => x.PlcConnection)
                .WithMany(x => x.Stations)
                .HasForeignKey(x => x.PlcConnectionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<TagDefinition>(e =>
        {
            e.Property(x => x.Purpose)
                .HasColumnType("INTEGER")
                .HasDefaultValue(DataTrace.Domain.Enums.TagPurpose.QualityMeasurement);
            e.Property(x => x.EvaluationMode)
                .HasColumnType("INTEGER")
                .HasDefaultValue(DataTrace.Domain.Enums.TagEvaluationMode.NumericRange);
            e.HasIndex(x => new { x.StationId, x.Name }).IsUnique();
        });
        builder.Entity<StationAlarmDefinition>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(64).IsRequired();
            e.Property(x => x.PlcAddress).HasMaxLength(64);
            e.Property(x => x.Remark).HasMaxLength(200);
            e.HasIndex(x => new { x.StationId, x.Name }).IsUnique();
            e.HasOne(x => x.Station)
                .WithMany(x => x.Alarms)
                .HasForeignKey(x => x.StationId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.TagDefinition)
                .WithMany()
                .HasForeignKey(x => x.TagDefinitionId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<CurveDefinition>(e =>
        {
            e.HasIndex(x => new { x.StationId, x.Code, x.PositionIndex }).IsUnique();
        });

        builder.Entity<CurveCriterion>(e =>
        {
            e.HasIndex(x => x.CurveDefinitionId);
            e.HasOne(x => x.CurveDefinition)
                .WithMany(x => x.Criteria)
                .HasForeignKey(x => x.CurveDefinitionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Recipe>(e =>
        {
            e.Property(x => x.Model).HasMaxLength(DataTrace.Domain.Validation.ProductModelRules.MaxLength);
            e.HasIndex(x => x.Code).IsUnique();
        });

        builder.Entity<WorkOrder>(e =>
        {
            e.Property(x => x.Code).HasMaxLength(DataTrace.Domain.Validation.WorkOrderRules.MaxCodeLength).IsRequired();
            e.Property(x => x.Model).HasMaxLength(DataTrace.Domain.Validation.ProductModelRules.MaxLength);
            e.Property(x => x.Remark).HasMaxLength(DataTrace.Domain.Validation.WorkOrderRules.MaxRemarkLength);
            e.HasIndex(x => x.Code).IsUnique();
            e.HasOne(x => x.Recipe)
                .WithMany()
                .HasForeignKey(x => x.RecipeId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<CurveBaselineVersion>(e =>
        {
            e.Property(x => x.CurveCode).HasMaxLength(64);
            e.Property(x => x.CurveName).HasMaxLength(128);
            e.Property(x => x.StationCode).HasMaxLength(64);
            e.Property(x => x.SeriesName).HasMaxLength(128);
            e.Property(x => x.RecipeCode).HasMaxLength(64);
            e.Property(x => x.CreatedBy).HasMaxLength(64);
            e.Property(x => x.ApprovedBy).HasMaxLength(64);
            e.HasIndex(x => new { x.CurveDefinitionId, x.SeriesName, x.RecipeCode, x.Version });
            e.HasIndex(x => new { x.RecipeCode, x.IsActive });
        });

        builder.Entity<ShiftHandoverReport>(e =>
        {
            e.HasIndex(x => x.ShiftCode).IsUnique();
            e.HasIndex(x => x.ShiftStart);
            e.Property(x => x.ShiftCode).HasMaxLength(32).IsRequired();
            e.Property(x => x.ShiftLabel).HasMaxLength(80).IsRequired();
            e.Property(x => x.ShiftName).HasMaxLength(20).IsRequired();
            e.Property(x => x.GeneratedBy).HasMaxLength(128).IsRequired();
            e.Property(x => x.AcknowledgedBy).HasMaxLength(128);
        });

        builder.Entity<ShiftHandoverAnomaly>(e =>
        {
            e.HasIndex(x => new { x.ReportId, x.SortOrder });
            e.Property(x => x.Title).HasMaxLength(300).IsRequired();
            e.HasOne(x => x.Report)
                .WithMany(x => x.Anomalies)
                .HasForeignKey(x => x.ReportId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ShiftHandoverItem>(e =>
        {
            e.HasIndex(x => new { x.ReportId, x.Status });
            e.Property(x => x.Text).HasMaxLength(1000).IsRequired();
            e.HasOne(x => x.Report)
                .WithMany(x => x.Items)
                .HasForeignKey(x => x.ReportId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<FaultKnowledgeCase>(e =>
        {
            e.HasIndex(x => x.CaseNumber).IsUnique();
            e.HasIndex(x => x.SourceIncidentId).IsUnique();
            e.HasIndex(x => new { x.StationCode, x.AlarmCode });
            e.HasIndex(x => x.UpdatedAt);
            e.Property(x => x.CaseNumber).HasMaxLength(40).IsRequired();
            e.Property(x => x.Symptom).HasMaxLength(300).IsRequired();
            e.Property(x => x.EquipmentName).HasMaxLength(200).IsRequired();
            e.Property(x => x.StationCode).HasMaxLength(60).IsRequired();
            e.Property(x => x.PlcBrand).HasMaxLength(60).IsRequired();
            e.Property(x => x.AlarmCode).HasMaxLength(120).IsRequired();
            e.Property(x => x.RootCause).HasMaxLength(4000).IsRequired();
            e.Property(x => x.Solution).HasMaxLength(4000).IsRequired();
            e.Property(x => x.VerificationResult).HasMaxLength(2000).IsRequired();
            e.Property(x => x.ConfigChangeRecord).HasMaxLength(4000).IsRequired();
            e.Property(x => x.CreatedBy).HasMaxLength(128).IsRequired();
            e.Property(x => x.UpdatedBy).HasMaxLength(128).IsRequired();
            e.Property(x => x.SourceIncidentNumber).HasMaxLength(60);
            e.Property(x => x.SourceIncidentTitle).HasMaxLength(300);
        });

        builder.Entity<QualityIncident>(e =>
        {
            e.HasIndex(x => x.IncidentNumber).IsUnique();
            e.HasIndex(x => x.RequestId).IsUnique();
            e.HasIndex(x => new { x.Status, x.UpdatedAt });
            e.HasIndex(x => new { x.Status, x.DueAt });
            e.HasIndex(x => new { x.Owner, x.Status });
            e.Property(x => x.Version).IsConcurrencyToken();
        });

        builder.Entity<QualityIncidentEvidence>(e =>
        {
            e.HasIndex(x => new { x.IncidentId, x.MonthKey, x.RecordId }).IsUnique();
            e.HasIndex(x => new { x.MonthKey, x.RecordId });
            e.HasOne(x => x.Incident)
                .WithMany(x => x.Evidence)
                .HasForeignKey(x => x.IncidentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<QualityIncidentActivity>(e =>
        {
            e.HasIndex(x => new { x.IncidentId, x.CreatedAt });
            e.HasOne(x => x.Incident)
                .WithMany(x => x.Activities)
                .HasForeignKey(x => x.IncidentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<QualityIncidentAttachment>(e =>
        {
            e.HasIndex(x => new { x.IncidentId, x.UploadedAt });
            e.HasIndex(x => x.Sha256Hash);
            e.Property(x => x.FileName).HasMaxLength(260).IsRequired();
            e.Property(x => x.ContentType).HasMaxLength(128).IsRequired();
            e.Property(x => x.Sha256Hash).HasMaxLength(64).IsRequired();
            e.Property(x => x.SourceType).HasMaxLength(64).IsRequired();
            e.Property(x => x.SourceReference).HasMaxLength(260).IsRequired();
            e.Property(x => x.StoragePath).HasMaxLength(500).IsRequired();
            e.Property(x => x.UploadedBy).HasMaxLength(128).IsRequired();
            e.HasOne(x => x.Incident)
                .WithMany(x => x.Attachments)
                .HasForeignKey(x => x.IncidentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<RecipeLimit>(e =>
        {
            // 一个型号对一个点位只能有一条覆盖行，否则解析时取值不确定。
            e.HasIndex(x => new { x.RecipeId, x.TagId }).IsUnique();
            e.HasOne(x => x.Recipe)
                .WithMany(x => x.Limits)
                .HasForeignKey(x => x.RecipeId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ActiveSessionIndex>(e =>
        {
            e.HasIndex(x => x.PalletCode).IsUnique();
            e.HasIndex(x => x.SerialNo);
            e.HasIndex(x => x.StartTime);
        });

        builder.Entity<SerialCounter>(e => e.HasIndex(x => x.DayKey).IsUnique());
        builder.Entity<AuditLog>(e =>
        {
            e.HasIndex(x => x.Time);
            // 审计页高频筛选：按动作/用户/实体类型 + 时间、按关联号追踪同一条业务链路。
            e.HasIndex(x => new { x.Action, x.Time });
            e.HasIndex(x => new { x.UserName, x.Time });
            e.HasIndex(x => new { x.EntityType, x.Time });
            e.HasIndex(x => x.CorrelationId);
        });
        builder.Entity<ConfigurationRevision>(e =>
        {
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => x.ParentRevisionId);
            e.Property(x => x.SnapshotJson).IsRequired();
            e.Property(x => x.DiffJson).IsRequired();
            // 旧库升级时由迁移补列默认值把历史修订按 Published 兼容；模型侧不再声明默认值，
            // 否则 EF 会把 Draft(0) 当成“未设置”而省略列，落库变成 DB 默认值 Published。
            e.Property(x => x.Status).HasColumnType("INTEGER");
            e.Property(x => x.RolloutStage).HasColumnType("INTEGER");
            e.Property(x => x.VerificationStatus).HasColumnType("INTEGER");
            e.Property(x => x.ContentHash).IsRequired();
        });
        builder.Entity<ConfigurationReviewEntry>(e =>
        {
            e.HasIndex(x => x.DraftId);
            e.HasIndex(x => x.SubmittedAt);
            e.HasIndex(x => new { x.Decision, x.SubmittedAt });
            e.Property(x => x.SubmittedBy).HasMaxLength(256).IsRequired();
            e.Property(x => x.Reviewer).HasMaxLength(256);
            e.Property(x => x.PublishedBy).HasMaxLength(256);
            e.Property(x => x.SnapshotHash).HasMaxLength(128);
        });
        builder.Entity<RecipeRecalculationRun>(e =>
        {
            e.HasIndex(x => x.DraftId);
            e.HasIndex(x => x.CreatedAt);
            e.Property(x => x.RecipeCode).HasMaxLength(128).IsRequired();
            e.Property(x => x.CreatedBy).HasMaxLength(256).IsRequired();
        });
        builder.Entity<AlarmIncident>(e =>
        {
            e.HasIndex(x => x.RaisedAt);
            e.HasIndex(x => x.DedupKey);
            e.HasIndex(x => new { x.Status, x.RaisedAt });
            e.HasIndex(x => x.Key);
            e.HasIndex(x => x.RootIncidentId);
            e.HasIndex(x => x.ParentIncidentId);
            e.HasIndex(x => x.ClusterKey);
            e.HasIndex(x => x.StormId);
            e.HasIndex(x => x.SuppressedUntil);
            e.Property(x => x.Key).HasMaxLength(256).IsRequired();
            e.Property(x => x.Message).HasMaxLength(1000).IsRequired();
            e.Property(x => x.ClusterKey).HasMaxLength(256);
        });
        builder.Entity<AlarmIncidentTransition>(e =>
        {
            e.HasIndex(x => new { x.IncidentId, x.OccurredAt });
            e.HasOne(x => x.Incident)
                .WithMany()
                .HasForeignKey(x => x.IncidentId)
                .OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<AlarmOccurrenceEvidence>(e =>
        {
            e.HasIndex(x => new { x.IncidentId, x.OccurrenceIndex }).IsUnique();
            e.HasIndex(x => new { x.IncidentId, x.OccurredAt });
            e.HasOne(x => x.Incident)
                .WithMany()
                .HasForeignKey(x => x.IncidentId)
                .OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<McpAccessToken>(e =>
        {
            e.Property(x => x.UserName).HasMaxLength(256).IsRequired();
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.Prefix).HasMaxLength(16).IsRequired();
            e.Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.Scopes).HasMaxLength(512).IsRequired();
            e.Property(x => x.CreatedBy).HasMaxLength(256).IsRequired();
            e.Property(x => x.RevokedBy).HasMaxLength(256);
            e.Property(x => x.LastUsedIp).HasMaxLength(64);
            e.HasIndex(x => x.UserName);
        });
        builder.Entity<MesOutboxItem>(e =>
        {
            e.HasIndex(x => new { x.Status, x.NextAttemptAt, x.CreatedAt });
            e.HasIndex(x => x.EventId).IsUnique();
            // 幂等键唯一：同一业务事件重复创建 MES Outbox 时由数据库兜底拒绝。
            e.HasIndex(x => x.IdempotencyKey)
                .IsUnique()
                .HasFilter("\"IdempotencyKey\" IS NOT NULL");
        });
        builder.Entity<ProductGenealogyBinding>(e =>
        {
            e.Property(x => x.ProductSerialNo).HasMaxLength(128).IsRequired();
            e.Property(x => x.ComponentSerialNo).HasMaxLength(128).IsRequired();
            e.Property(x => x.ComponentBatchNo).HasMaxLength(128).IsRequired();
            e.Property(x => x.ComponentPartNo).HasMaxLength(128).IsRequired();
            e.Property(x => x.ComponentName).HasMaxLength(128).IsRequired();
            e.Property(x => x.Supplier).HasMaxLength(128).IsRequired();
            e.Property(x => x.StationCode).HasMaxLength(64).IsRequired();
            e.Property(x => x.BoundBy).HasMaxLength(64).IsRequired();
            e.Property(x => x.Remark).HasMaxLength(300);
            e.Property(x => x.UnboundBy).HasMaxLength(64);
            e.Property(x => x.UnbindReason).HasMaxLength(300);
            e.Property(x => x.MonthKey).HasMaxLength(16);
            e.Property(x => x.EventIdentity).HasMaxLength(128);
            e.HasIndex(x => x.ProductSerialNo);
            e.HasIndex(x => x.ComponentSerialNo);
            e.HasIndex(x => x.ComponentBatchNo);
            e.HasIndex(x => x.ComponentPartNo);
            e.HasIndex(x => new { x.ProductSerialNo, x.IsActive });
            e.HasIndex(x => new { x.ComponentSerialNo, x.IsActive });
        });
        builder.Entity<ProductReworkRecord>(e =>
        {
            e.Property(x => x.ProductSerialNo).HasMaxLength(128).IsRequired();
            e.Property(x => x.StationCode).HasMaxLength(64).IsRequired();
            e.Property(x => x.Reason).HasMaxLength(300).IsRequired();
            e.Property(x => x.Operator).HasMaxLength(64).IsRequired();
            e.Property(x => x.Remark).HasMaxLength(300);
            e.Property(x => x.CollectMonthKey).HasMaxLength(16);
            e.HasIndex(x => x.ProductSerialNo);
            e.HasIndex(x => x.OccurredAt);
            e.HasIndex(x => new { x.ProductSerialNo, x.OccurredAt });
        });
        builder.Entity<TestEquipment>(e =>
        {
            e.Property(x => x.Code).HasMaxLength(64).IsRequired();
            e.Property(x => x.Name).HasMaxLength(128).IsRequired();
            e.Property(x => x.StationCode).HasMaxLength(64).IsRequired();
            e.Property(x => x.Model).HasMaxLength(128).IsRequired();
            e.Property(x => x.SerialNumber).HasMaxLength(128).IsRequired();
            e.Property(x => x.CalibrationCertificateNo).HasMaxLength(128);
            e.Property(x => x.CalibrationAgency).HasMaxLength(128);
            e.Property(x => x.Remark).HasMaxLength(300);
            e.Property(x => x.UpdatedBy).HasMaxLength(64).IsRequired();
            e.HasIndex(x => x.Code).IsUnique();
            e.HasIndex(x => x.StationCode);
        });

        builder.Entity<DataQualityReport>(e =>
        {
            e.Property(x => x.ReportDate).HasMaxLength(16).IsRequired();
            e.Property(x => x.TriggerSource).HasMaxLength(32).IsRequired();
            e.Property(x => x.Summary).HasMaxLength(500);
            e.HasIndex(x => x.ReportDate);
            e.HasIndex(x => x.GeneratedAtUtc);
        });

        builder.Entity<DataQualityScoreEntry>(e =>
        {
            e.Property(x => x.LineName).HasMaxLength(64).IsRequired();
            e.Property(x => x.StationCode).HasMaxLength(64);
            e.Property(x => x.StationName).HasMaxLength(128);
            e.Property(x => x.BreakdownJson).IsRequired();
            e.HasIndex(x => new { x.ReportId, x.ScopeType });
            e.HasOne(x => x.Report)
                .WithMany(x => x.Scores)
                .HasForeignKey(x => x.ReportId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<DataQualityIssue>(e =>
        {
            e.Property(x => x.Fingerprint).HasMaxLength(128).IsRequired();
            e.Property(x => x.Title).HasMaxLength(200).IsRequired();
            e.Property(x => x.Description).HasMaxLength(1000).IsRequired();
            e.Property(x => x.LineName).HasMaxLength(64).IsRequired();
            e.Property(x => x.StationCode).HasMaxLength(64);
            e.Property(x => x.TagName).HasMaxLength(128);
            e.Property(x => x.MonthKey).HasMaxLength(16);
            e.Property(x => x.SerialNo).HasMaxLength(128);
            e.Property(x => x.PalletCode).HasMaxLength(128);
            e.Property(x => x.ArchivePath).HasMaxLength(500);
            e.Property(x => x.SourceDetailJson).IsRequired();
            e.Property(x => x.DispositionBy).HasMaxLength(128);
            e.Property(x => x.DispositionReason).HasMaxLength(500);
            e.Property(x => x.RepairAction).HasMaxLength(128);
            e.HasIndex(x => x.Fingerprint).IsUnique();
            e.HasIndex(x => new { x.Status, x.DetectedAtUtc });
            e.HasIndex(x => new { x.Kind, x.Status });
            e.HasIndex(x => new { x.LineName, x.StationId, x.Status });
        });

        builder.Entity<PlannedDowntimeSchedule>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(128).IsRequired();
            e.Property(x => x.Category).HasMaxLength(64).IsRequired();
            e.Property(x => x.Reason).HasMaxLength(300).IsRequired();
            e.Property(x => x.CreatedBy).HasMaxLength(128).IsRequired();
            e.Property(x => x.UpdatedBy).HasMaxLength(128);
            e.HasIndex(x => new { x.IsActive, x.StartTimeUtc, x.EndTimeUtc });
            e.HasIndex(x => new { x.LineId, x.StationId });
        });

        builder.Entity<DowntimeClassificationOverride>(e =>
        {
            e.Property(x => x.EventKey).HasMaxLength(200).IsRequired();
            e.Property(x => x.Classification).HasMaxLength(64).IsRequired();
            e.Property(x => x.Reason).HasMaxLength(300).IsRequired();
            e.Property(x => x.UpdatedBy).HasMaxLength(128).IsRequired();
            e.HasIndex(x => x.EventKey).IsUnique();
            e.HasIndex(x => new { x.StartTimeUtc, x.EndTimeUtc });
        });

        builder.Entity<EquipmentAsset>(e =>
        {
            e.Property(x => x.AssetCode).HasMaxLength(64).IsRequired();
            e.Property(x => x.Name).HasMaxLength(128).IsRequired();
            e.Property(x => x.Manufacturer).HasMaxLength(128);
            e.Property(x => x.Model).HasMaxLength(128);
            e.Property(x => x.SerialNumber).HasMaxLength(128);
            e.Property(x => x.FirmwareVersion).HasMaxLength(64);
            e.Property(x => x.Location).HasMaxLength(128);
            e.Property(x => x.Owner).HasMaxLength(64);
            e.Property(x => x.Remark).HasMaxLength(500);
            e.Property(x => x.UpdatedBy).HasMaxLength(64).IsRequired();
            e.HasIndex(x => x.AssetCode).IsUnique();
            e.HasIndex(x => x.ParentAssetId);
            e.HasIndex(x => x.StationId);
            e.HasIndex(x => x.PlcConnectionId);
            e.HasIndex(x => x.LegacyTestEquipmentId);
            e.HasOne(x => x.ParentAsset)
                .WithMany(x => x.Children)
                .HasForeignKey(x => x.ParentAssetId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<MaintenancePlan>(e =>
        {
            e.Property(x => x.PlanCode).HasMaxLength(64).IsRequired();
            e.Property(x => x.Title).HasMaxLength(128).IsRequired();
            e.Property(x => x.DefaultAssignee).HasMaxLength(64);
            e.Property(x => x.UpdatedBy).HasMaxLength(64);
            e.HasIndex(x => x.PlanCode).IsUnique();
            e.HasIndex(x => new { x.AssetId, x.Enabled });
            e.HasOne(x => x.Asset)
                .WithMany(x => x.MaintenancePlans)
                .HasForeignKey(x => x.AssetId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<MaintenanceTask>(e =>
        {
            e.Property(x => x.TaskNumber).HasMaxLength(64).IsRequired();
            e.Property(x => x.Title).HasMaxLength(128).IsRequired();
            e.Property(x => x.AssignedTo).HasMaxLength(64);
            e.Property(x => x.CompletedBy).HasMaxLength(64);
            e.HasIndex(x => x.TaskNumber).IsUnique();
            e.HasIndex(x => new { x.Status, x.DueAt });
            e.HasOne(x => x.Asset)
                .WithMany(x => x.MaintenanceTasks)
                .HasForeignKey(x => x.AssetId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Plan)
                .WithMany(x => x.Tasks)
                .HasForeignKey(x => x.PlanId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<RepairRecord>(e =>
        {
            e.Property(x => x.RepairNumber).HasMaxLength(64).IsRequired();
            e.Property(x => x.Title).HasMaxLength(200).IsRequired();
            e.Property(x => x.ReportedBy).HasMaxLength(64).IsRequired();
            e.Property(x => x.AssignedTo).HasMaxLength(64);
            e.Property(x => x.CompletedBy).HasMaxLength(64);
            e.Property(x => x.VerifiedBy).HasMaxLength(64);
            e.HasIndex(x => x.RepairNumber).IsUnique();
            e.HasIndex(x => new { x.AssetId, x.Status });
            e.HasIndex(x => x.AlarmIncidentId);
            e.HasOne(x => x.Asset)
                .WithMany(x => x.RepairRecords)
                .HasForeignKey(x => x.AssetId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<RepairAttachment>(e =>
        {
            e.Property(x => x.FileName).HasMaxLength(260).IsRequired();
            e.Property(x => x.ContentType).HasMaxLength(128).IsRequired();
            e.Property(x => x.Sha256Hash).HasMaxLength(64).IsRequired();
            e.Property(x => x.SourceType).HasMaxLength(64).IsRequired();
            e.Property(x => x.StoragePath).HasMaxLength(500).IsRequired();
            e.Property(x => x.UploadedBy).HasMaxLength(64).IsRequired();
            e.HasIndex(x => new { x.RepairRecordId, x.UploadedAt });
            e.HasIndex(x => x.Sha256Hash);
            e.HasOne(x => x.RepairRecord)
                .WithMany(x => x.Attachments)
                .HasForeignKey(x => x.RepairRecordId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<DowntimeRecord>(e =>
        {
            e.Property(x => x.Reason).HasMaxLength(300);
            e.Property(x => x.RecordedBy).HasMaxLength(64).IsRequired();
            e.HasIndex(x => new { x.AssetId, x.StartedAt });
            e.HasIndex(x => x.AlarmIncidentId);
            e.HasOne(x => x.Asset)
                .WithMany(x => x.DowntimeRecords)
                .HasForeignKey(x => x.AssetId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<SparePart>(e =>
        {
            e.Property(x => x.PartCode).HasMaxLength(64).IsRequired();
            e.Property(x => x.Name).HasMaxLength(128).IsRequired();
            e.Property(x => x.Unit).HasMaxLength(32).IsRequired();
            e.Property(x => x.UpdatedBy).HasMaxLength(64);
            e.HasIndex(x => x.PartCode).IsUnique();
        });

        builder.Entity<SparePartUsage>(e =>
        {
            e.Property(x => x.UsedBy).HasMaxLength(64).IsRequired();
            e.HasIndex(x => new { x.AssetId, x.UsedAt });
            e.HasOne(x => x.SparePart)
                .WithMany()
                .HasForeignKey(x => x.SparePartId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.RepairRecord)
                .WithMany(x => x.SparePartUsages)
                .HasForeignKey(x => x.RepairRecordId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<CalibrationRecord>(e =>
        {
            e.Property(x => x.CertificateNo).HasMaxLength(128);
            e.Property(x => x.Agency).HasMaxLength(128);
            e.Property(x => x.CalibratedBy).HasMaxLength(64).IsRequired();
            e.HasIndex(x => new { x.AssetId, x.CalibratedAt });
            e.HasOne(x => x.Asset)
                .WithMany(x => x.CalibrationRecords)
                .HasForeignKey(x => x.AssetId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<PlcAssetChangeHistory>(e =>
        {
            e.Property(x => x.PreviousPlcName).HasMaxLength(128);
            e.Property(x => x.NewPlcName).HasMaxLength(128);
            e.Property(x => x.Reason).HasMaxLength(300);
            e.Property(x => x.ChangedBy).HasMaxLength(64).IsRequired();
            e.HasIndex(x => new { x.AssetId, x.ChangedAt });
            e.HasOne(x => x.Asset)
                .WithMany(x => x.PlcChangeHistory)
                .HasForeignKey(x => x.AssetId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<WebhookSubscription>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.TargetUrl).HasMaxLength(500).IsRequired();
            e.Property(x => x.EventTypes).HasMaxLength(1000).IsRequired();
            e.Property(x => x.Secret).HasMaxLength(256);
            e.Property(x => x.CreatedBy).HasMaxLength(128);
            e.Property(x => x.LastDeliveryStatus).HasMaxLength(64);
            e.HasIndex(x => x.Enabled);
        });

        builder.Entity<PlcParameterCurrent>(e =>
        {
            e.HasKey(x => x.TagId);
            e.Property(x => x.TagId).ValueGeneratedNever();
            e.Property(x => x.Value).HasMaxLength(128).IsRequired();
        });

        builder.Entity<PlcParameterChange>(e =>
        {
            e.Property(x => x.StationCode).HasMaxLength(64).IsRequired();
            e.Property(x => x.TagName).HasMaxLength(128).IsRequired();
            e.Property(x => x.Address).HasMaxLength(64);
            e.Property(x => x.OldValue).HasMaxLength(128);
            e.Property(x => x.NewValue).HasMaxLength(128);
            e.Property(x => x.Summary).HasMaxLength(300);
            e.HasIndex(x => new { x.TagId, x.ChangedAt });
            e.HasIndex(x => x.ChangedAt);
        });

        builder.Entity<StationAlarmEpisode>(e =>
        {
            e.Property(x => x.StationCode).HasMaxLength(64).IsRequired();
            e.Property(x => x.Reason).HasMaxLength(300).IsRequired();
            e.HasIndex(x => new { x.StationId, x.AlarmAt });
            e.HasIndex(x => x.RecoveredAt);
        });

        builder.Entity<StationNgEvent>(e =>
        {
            e.Property(x => x.StationCode).HasMaxLength(64).IsRequired();
            e.Property(x => x.Category).HasMaxLength(64).IsRequired();
            e.Property(x => x.Detail).HasMaxLength(200);
            e.HasIndex(x => new { x.StationId, x.OccurredAt });
        });

        builder.Entity<StationNgCounter>(e =>
        {
            e.Property(x => x.StationCode).HasMaxLength(64).IsRequired();
            e.Property(x => x.Category).HasMaxLength(64).IsRequired();
            e.HasIndex(x => new { x.StationId, x.Category }).IsUnique();
        });

        builder.Entity<WebhookDeliveryOutbox>(e =>
        {
            e.Property(x => x.EventId).HasMaxLength(64).IsRequired();
            e.Property(x => x.EventType).HasMaxLength(64).IsRequired();
            e.Property(x => x.PayloadJson).IsRequired();
            e.Property(x => x.Status).HasMaxLength(32).IsRequired();
            e.Property(x => x.LastError).HasMaxLength(512);
            e.HasIndex(x => new { x.Status, x.NextAttemptAt });
            e.HasIndex(x => x.SubscriptionId);
            e.HasIndex(x => x.EventId);
        });
    }
}
