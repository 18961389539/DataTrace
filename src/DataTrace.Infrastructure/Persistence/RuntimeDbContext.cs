using DataTrace.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

public sealed class RuntimeDbContext : DbContext
{
    public RuntimeDbContext(DbContextOptions<RuntimeDbContext> options) : base(options)
    {
    }

    public DbSet<PalletSession> PalletSessions => Set<PalletSession>();
    public DbSet<CollectRecord> CollectRecords => Set<CollectRecord>();
    public DbSet<ProductRecord> ProductRecords => Set<ProductRecord>();
    public DbSet<TagValue> TagValues => Set<TagValue>();
    public DbSet<CurveRecord> CurveRecords => Set<CurveRecord>();
    public DbSet<CurveFeature> CurveFeatures => Set<CurveFeature>();
    public DbSet<MesOutboxIntent> MesOutboxIntents => Set<MesOutboxIntent>();
    public DbSet<SessionIndexIntent> SessionIndexIntents => Set<SessionIndexIntent>();
    public DbSet<PendingWriteBack> PendingWriteBacks => Set<PendingWriteBack>();
    public DbSet<CollectionEventReceipt> CollectionEventReceipts => Set<CollectionEventReceipt>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        configurationBuilder.Properties<DateTime?>().HaveConversion<NullableUtcDateTimeConverter>();
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.Entity<PalletSession>(e =>
        {
            e.HasIndex(x => x.SerialNo).IsUnique();
            e.HasIndex(x => new { x.PalletCode, x.StartTime });
            // 会话列表默认按开始时间排序；已完工件统计按 (状态, 结束时间) 过滤。
            e.HasIndex(x => new { x.StartTime, x.Id });
            e.HasIndex(x => new { x.Status, x.EndTime });
            e.HasIndex(x => x.WorkOrderId);
        });

        builder.Entity<CollectRecord>(e =>
        {
            e.HasIndex(x => x.TriggerTime);
            e.HasIndex(x => new { x.PalletCode, x.TriggerTime });
            e.HasIndex(x => x.PalletSessionId);
            e.HasIndex(x => new { x.StationId, x.TriggerTime });
            e.HasIndex(x => x.SerialNo);
            e.HasIndex(x => x.ConfigurationRevisionId);
            // 查询页默认按 (TriggerTime, Id) 全序分页，复合索引可直接满足过滤 + 排序 + 游标。
            e.HasIndex(x => new { x.TriggerTime, x.Id });
            // 查询页按耗时排序/深分页：复合索引覆盖 ORDER BY DurationMs, Id 与库侧游标。
            e.HasIndex(x => new { x.DurationMs, x.Id });
            e.HasIndex(x => new { x.RecipeCode, x.TriggerTime });
            e.HasIndex(x => new { x.StationId, x.CompleteTime });
            e.HasIndex(x => x.CompleteTime);
            e.HasIndex(x => new { x.WorkOrderId, x.TriggerTime });
            // 统一事件唯一性模型：防止 PLC 重复触发、重启重复落库、补传/并发送重复记录。
            // 未带设备批次的记录沿用原唯一索引；带可追溯设备批次的新记录走批次索引，
            // 这样设备更换或事件号归零换批次后，同一事件号不会与旧批次互相撞唯一约束。
            e.HasIndex(x => new { x.StationId, x.DeviceEventId })
                .IsUnique()
                .HasFilter("\"DeviceEventId\" IS NOT NULL AND \"DeviceBatch\" IS NULL");
            e.HasIndex(x => new { x.SiteId, x.DeviceId, x.DeviceBatch, x.StationId, x.DeviceEventId })
                .IsUnique()
                .HasFilter("\"DeviceEventId\" IS NOT NULL AND \"DeviceBatch\" IS NOT NULL");
            e.HasIndex(x => new { x.SiteId, x.DeviceId, x.StationId, x.DeviceBatch });
            e.HasIndex(x => new { x.StationId, x.PalletCode, x.TriggerTime })
                .IsUnique()
                .HasFilter("\"EventIdentity\" IS NOT NULL");
            e.HasIndex(x => new { x.PalletCode, x.StationId, x.SerialNo })
                .IsUnique()
                .HasFilter("\"EventIdentity\" IS NOT NULL");
            e.HasIndex(x => x.EventIdentity);
            e.HasIndex(x => x.ShiftCode);
            e.HasOne(x => x.PalletSession)
                .WithMany(x => x.Records)
                .HasForeignKey(x => x.PalletSessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<TagValue>(e =>
        {
            e.Property(x => x.UnitSnapshot).HasColumnType("TEXT");
            e.Property(x => x.PurposeSnapshot).HasColumnType("INTEGER");
            e.HasIndex(x => x.CollectRecordId);
            e.HasIndex(x => new { x.TagId, x.NumericValue });
            // 超限/预警筛选走 EXISTS 关联，按 (记录, 点名, 标记) 覆盖过滤列。
            e.HasIndex(x => new { x.CollectRecordId, x.TagName, x.IsOutOfLimit, x.IsWarning });
            e.HasIndex(x => new { x.IsOutOfLimit, x.CollectRecordId });
            e.HasIndex(x => new { x.IsWarning, x.CollectRecordId });
        });

        builder.Entity<CurveRecord>(e =>
        {
            e.HasIndex(x => x.CollectRecordId);
            e.HasIndex(x => x.CurveDefinitionId);
        });
        builder.Entity<CurveFeature>(e =>
        {
            e.HasIndex(x => x.CurveRecordId);
            // 特征表会被 SPC / 异常检测按序列维度批量扫，补一个 (角色, 序列名) 组合索引。
            e.HasIndex(x => new { x.Role, x.SeriesName });
            e.HasIndex(x => new { x.SeriesName, x.CurveRecordId });
            e.HasOne(x => x.CurveRecord)
                .WithMany(x => x.Features)
                .HasForeignKey(x => x.CurveRecordId)
                .OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<ProductRecord>(e =>
        {
            e.HasIndex(x => x.CollectRecordId);
            e.HasIndex(x => x.SerialNo);
        });
        builder.Entity<MesOutboxIntent>(e =>
        {
            e.HasIndex(x => x.EventId).IsUnique();
            e.HasIndex(x => new { x.PublishedAt, x.CreatedAt });
        });
        // 在制索引意图：对账器只扫未决（AppliedAt 为空）的行，按产生顺序重放。
        // 在制索引意图表由运行库迁移链建出，模型这里保持同一形状。
        builder.Entity<SessionIndexIntent>(e =>
        {
            e.HasIndex(x => new { x.AppliedAt, x.CreatedAt });
        });
        // 待确认回写：触发命中按工站查最早未确认件；(流水号, 工站) 唯一，同一事件绝不留两张留证。
        builder.Entity<PendingWriteBack>(e =>
        {
            e.HasIndex(x => new { x.StationId, x.ConfirmedAt });
            e.HasIndex(x => new { x.ConfirmedAt, x.CreatedAt });
            e.HasIndex(x => new { x.ManualReviewRequired, x.ConfirmedAt });
            e.HasIndex(x => x.CollectRecordId).IsUnique();
        });

        builder.Entity<CollectionEventReceipt>(e =>
        {
            e.HasIndex(x => x.EventIdentity).IsUnique();
            e.HasIndex(x => new { x.StationId, x.DeviceEventId })
                .IsUnique()
                .HasFilter("\"DeviceEventId\" IS NOT NULL AND \"DeviceBatch\" IS NULL");
            e.HasIndex(x => new { x.SiteId, x.DeviceId, x.DeviceBatch, x.StationId, x.DeviceEventId })
                .IsUnique()
                .HasFilter("\"DeviceEventId\" IS NOT NULL AND \"DeviceBatch\" IS NOT NULL");
            e.HasIndex(x => new { x.ProcessingStatus, x.UpdatedAtUtc });
            e.HasIndex(x => new { x.StationId, x.TriggerTimeUtc });
        });
    }
}
