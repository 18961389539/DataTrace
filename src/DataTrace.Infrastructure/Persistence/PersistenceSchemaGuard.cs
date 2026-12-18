using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// 配置库与运行库的结构版本守卫：两者都必须把所属迁移链跑到最新，
/// 运行库还必须达到 <see cref="RuntimeSchema.CurrentVersion"/>，避免"配置库新、月库旧"的半升级状态放行。
/// </summary>
public static class PersistenceSchemaGuard
{
    public static void EnsureCurrent(DbContext db, string databaseLabel)
    {
        var pending = db.Database.GetPendingMigrations().ToList();
        if (pending.Count > 0)
        {
            throw new InvalidOperationException(
                $"{databaseLabel} 存在未应用的正式迁移：{string.Join(", ", pending)}");
        }
    }

    public static void EnsureRuntimeCurrent(RuntimeDbContext db, string monthKey)
    {
        EnsureCurrent(db, $"运行库 {monthKey}");
        var version = RuntimeSchema.GetVersion(db);
        if (version != RuntimeSchema.CurrentVersion)
        {
            throw new InvalidOperationException(
                $"运行库 {monthKey} 结构版本为 {version}，期望 {RuntimeSchema.CurrentVersion}；请检查迁移与兼容补丁");
        }
    }

    /// <summary>最新迁移 Id，用于诊断与测试中核对两条迁移链都已被识别。</summary>
    public static string? LatestMigration(DbContext db)
        => db.Database.GetMigrations().LastOrDefault();
}
