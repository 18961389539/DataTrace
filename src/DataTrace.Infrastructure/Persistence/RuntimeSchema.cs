using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// 月份库结构版本戳。空库由 EF 迁移链建到当前结构后写入当前版本；
/// 已是当前结构的库打开时核对并保持该版本。
/// </summary>
public static class RuntimeSchema
{
    public const int CurrentVersion = 25;

    /// <summary>确保版本表存在，并把当前库标成 <see cref="CurrentVersion"/>。</summary>
    public static void StampCurrent(RuntimeDbContext ctx)
    {
        EnsureVersionTable(ctx);
        WriteVersion(ctx, CurrentVersion);
    }

    /// <summary>读取月库当前结构版本（不改库结构）。</summary>
    public static int GetVersion(RuntimeDbContext ctx)
    {
        EnsureVersionTable(ctx);
        return ReadVersion(ctx);
    }

    private static void EnsureVersionTable(RuntimeDbContext ctx)
    {
        ctx.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS "RuntimeSchemaVersion" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_RuntimeSchemaVersion" PRIMARY KEY,
                "Version" INTEGER NOT NULL
            );
            """);
    }

    private static int ReadVersion(RuntimeDbContext ctx)
    {
        var connection = ctx.Database.GetDbConnection();
        ctx.Database.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """SELECT "Version" FROM "RuntimeSchemaVersion" WHERE "Id" = 1""";
        var value = cmd.ExecuteScalar();
        return value is null or DBNull ? 0 : Convert.ToInt32(value);
    }

    private static void WriteVersion(RuntimeDbContext ctx, int version)
    {
        var connection = ctx.Database.GetDbConnection();
        ctx.Database.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO "RuntimeSchemaVersion" ("Id", "Version") VALUES (1, $v)
            ON CONFLICT("Id") DO UPDATE SET "Version" = $v
            """;
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = "$v";
        parameter.Value = version;
        cmd.Parameters.Add(parameter);
        cmd.ExecuteNonQuery();
    }
}
