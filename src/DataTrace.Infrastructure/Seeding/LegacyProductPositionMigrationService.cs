using System.Security.Cryptography;
using System.Text;
using DataTrace.Application.Configuration;
using DataTrace.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Seeding;

public sealed class LegacyProductPositionMigrationService : ILegacyProductPositionMigrationService
{
    private readonly ConfigDbContext _db;

    public LegacyProductPositionMigrationService(ConfigDbContext db)
    {
        _db = db;
    }

    public async Task<LegacyProductPositionMigrationPreview> PreviewAsync(CancellationToken cancellationToken = default)
    {
        var stations = await _db.Stations.AsNoTracking()
            .Include(s => s.Positions)
            .Include(s => s.Tags)
            .Include(s => s.Curves)
            .OrderBy(s => s.Sequence)
            .ThenBy(s => s.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var recipes = await _db.Recipes.AsNoTracking()
            .Include(r => r.Limits)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var inventory = new List<LegacyStationInventory>();
        var affected = new List<string>();
        var unsupported = new List<string>();
        foreach (var station in stations)
        {
            var positions = station.Positions
                .OrderBy(p => p.Index)
                .Select(p => new LegacyPositionInventory(p.Index, p.Name, p.OccupiedAddress))
                .ToList();
            var points = station.Tags
                .OrderBy(t => t.Id)
                .Select(tag => new LegacyPointInventory(
                    tag.Id,
                    tag.Name,
                    tag.Address,
                    tag.PositionIndex,
                    recipes.Where(recipe => recipe.Limits.Any(limit => limit.TagId == tag.Id))
                        .Select(recipe => recipe.Code)
                        .OrderBy(code => code, StringComparer.Ordinal)
                        .ToList()))
                .ToList();
            var curves = station.Curves
                .OrderBy(c => c.Id)
                .Select(curve => new LegacyCurveInventory(curve.Id, curve.Code, curve.Name, curve.PositionIndex))
                .ToList();
            var recipeRefs = points.SelectMany(p => p.RecipeReferences)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(code => code, StringComparer.Ordinal)
                .ToList();
            var needsConversion = station.PositionCount != 1
                || positions.Any(p => p.Index != 1 || !string.Equals(p.Name, "产品", StringComparison.Ordinal))
                || points.Any(p => p.PositionIndex != 1)
                || curves.Any(c => c.PositionIndex != 1);
            var isAffected = station.PositionCount != 1
                || positions.Any(p => p.Index != 1)
                || points.Any(p => p.PositionIndex != 1)
                || curves.Any(c => c.PositionIndex != 1);
            if (isAffected)
            {
                affected.Add(station.Code);
            }

            if (positions.Count == 0)
            {
                unsupported.Add($"{station.Code} 缺少产品位定义，无法核对映射");
            }

            if (positions.Any(p => p.Index <= 0) || points.Any(p => p.PositionIndex <= 0) || curves.Any(c => c.PositionIndex <= 0))
            {
                unsupported.Add($"{station.Code} 存在非法产品位索引（<= 0），需要先人工核对映射");
            }

            inventory.Add(new LegacyStationInventory(
                station.Id,
                station.Code,
                station.Name,
                station.PositionCount,
                station.Enabled,
                needsConversion,
                isAffected,
                positions,
                points,
                curves,
                recipeRefs));
        }

        var hasLegacy = affected.Count > 0 || inventory.Any(s => s.NeedsConversion);
        var checklist = new List<string>
        {
            "确认当前数据目录 config.db 已停止写入并完成可恢复备份",
            "逐站核对产品位、点位、曲线及其型号限值引用映射",
            "确认多出的产品位/点位/曲线可以移除或已另行归档",
            "显式执行迁移后重新检查工站配置并手动恢复采集"
        };
        var fingerprint = ComputeFingerprint(inventory);
        return new LegacyProductPositionMigrationPreview(
            hasLegacy,
            unsupported.Count == 0,
            inventory,
            affected,
            unsupported,
            checklist,
            fingerprint);
    }

    public async Task<LegacyProductPositionMigrationResult> ExecuteAsync(
        LegacyProductPositionMigrationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Confirmed)
        {
            throw new InvalidOperationException("未确认执行旧产品位显式迁移；配置保持不变。");
        }

        if (!request.BackupVerified || string.IsNullOrWhiteSpace(request.BackupPath))
        {
            throw new InvalidOperationException("必须先确认可恢复的数据库备份路径并完成备份验证，才能执行迁移。");
        }

        if (!request.MappingVerified)
        {
            throw new InvalidOperationException("必须先核对产品位、点位、曲线及配方引用映射，才能执行迁移。");
        }

        var preview = await PreviewAsync(cancellationToken).ConfigureAwait(false);
        if (!preview.CanExecute)
        {
            throw new InvalidOperationException($"当前配置暂不支持自动转换：{string.Join("；", preview.UnsupportedReasons)}");
        }

        if (!preview.HasLegacyMultiPositionConfig && !preview.Stations.Any(s => s.NeedsConversion))
        {
            return new LegacyProductPositionMigrationResult(
                false, request.BackupPath, 0, 0, 0, 0, [], preview.AffectedStations,
                "未发现需要转换的旧产品位配置，未做任何修改。");
        }

        if (!string.IsNullOrWhiteSpace(request.MappingFingerprint)
            && !string.Equals(request.MappingFingerprint, preview.MappingFingerprint, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("迁移预览指纹与当前配置不一致，请重新预览并核对映射。");
        }

        await CreateAndVerifyBackupAsync(request.BackupPath, cancellationToken).ConfigureAwait(false);

        var stations = await _db.Stations
            .Include(s => s.Positions)
            .Include(s => s.Tags)
            .Include(s => s.Curves)
            .OrderBy(s => s.Sequence)
            .ThenBy(s => s.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var convertedCodes = new List<string>();
        var removedPositions = 0;
        var removedPoints = 0;
        var removedCurves = 0;
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var station in stations)
        {
            if (station.PositionCount == 1
                && station.Positions.All(p => p.Index == 1 && string.Equals(p.Name, "产品", StringComparison.Ordinal))
                && station.Tags.All(t => t.PositionIndex == 1)
                && station.Curves.All(c => c.PositionIndex == 1))
            {
                continue;
            }

            station.PositionCount = 1;
            foreach (var extra in station.Positions.Where(p => p.Index != 1).ToList())
            {
                _db.ProductPositions.Remove(extra);
                removedPositions++;
            }

            var product = station.Positions.FirstOrDefault(p => p.Index == 1);
            if (product is not null)
            {
                product.Name = "产品";
            }

            foreach (var tag in station.Tags.Where(t => t.PositionIndex > 1).ToList())
            {
                _db.Tags.Remove(tag);
                removedPoints++;
            }

            foreach (var tag in station.Tags.Where(t => t.PositionIndex < 1))
            {
                tag.PositionIndex = 1;
            }

            foreach (var curve in station.Curves.Where(c => c.PositionIndex > 1).ToList())
            {
                _db.Curves.Remove(curve);
                removedCurves++;
            }

            foreach (var curve in station.Curves.Where(c => c.PositionIndex < 1))
            {
                curve.PositionIndex = 1;
            }

            convertedCodes.Add(station.Code);
        }

        if (convertedCodes.Count > 0)
        {
            var version = await _db.ConfigVersions.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (version is not null)
            {
                version.Version++;
            }

            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new LegacyProductPositionMigrationResult(
            convertedCodes.Count > 0,
            request.BackupPath,
            convertedCodes.Count,
            removedPositions,
            removedPoints,
            removedCurves,
            convertedCodes,
            preview.AffectedStations,
            "旧产品位配置已转换；原受影响工站仍保持暂停，请核对后手动恢复采集。历史采集记录未修改。");
    }

    private async Task CreateAndVerifyBackupAsync(string backupPath, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(backupPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (File.Exists(fullPath))
        {
            File.Delete(fullPath);
        }

        var escaped = fullPath.Replace("'", "''");
        await _db.Database.ExecuteSqlRawAsync("VACUUM INTO '" + escaped + "'", cancellationToken).ConfigureAwait(false);
        if (!File.Exists(fullPath))
        {
            throw new InvalidOperationException("数据库备份文件未生成，迁移已中止。");
        }

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (var integrity = connection.CreateCommand())
        {
            integrity.CommandText = "PRAGMA integrity_check;";
            var result = Convert.ToString(await integrity.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"备份校验失败（integrity_check={result}），迁移已中止。");
            }
        }

        await using (var count = connection.CreateCommand())
        {
            count.CommandText = "SELECT COUNT(*) FROM Stations;";
            var stations = Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            if (stations <= 0)
            {
                throw new InvalidOperationException("备份库中未读到工站清单，无法确认备份可恢复，迁移已中止。");
            }
        }
    }

    private static string ComputeFingerprint(IReadOnlyList<LegacyStationInventory> stations)
    {
        var text = string.Join("\n", stations.Select(station => string.Join("|",
            station.StationId,
            station.Code,
            station.PositionCount,
            string.Join(",", station.Positions.Select(p => $"{p.Index}:{p.Name}:{p.OccupiedAddress}")),
            string.Join(",", station.Points.Select(p => $"{p.TagId}:{p.PositionIndex}:{p.Address}:{string.Join("+", p.RecipeReferences)}")),
            string.Join(",", station.Curves.Select(c => $"{c.CurveId}:{c.PositionIndex}")))));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
}
