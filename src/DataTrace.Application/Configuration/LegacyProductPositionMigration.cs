namespace DataTrace.Application.Configuration;

public sealed record LegacyPositionInventory(
    int Index,
    string Name,
    string? OccupiedAddress);

public sealed record LegacyPointInventory(
    int TagId,
    string Name,
    string Address,
    int PositionIndex,
    IReadOnlyList<string> RecipeReferences);

public sealed record LegacyCurveInventory(
    int CurveId,
    string Code,
    string Name,
    int PositionIndex);

public sealed record LegacyStationInventory(
    int StationId,
    string Code,
    string Name,
    int PositionCount,
    bool Enabled,
    bool NeedsConversion,
    bool IsAffected,
    IReadOnlyList<LegacyPositionInventory> Positions,
    IReadOnlyList<LegacyPointInventory> Points,
    IReadOnlyList<LegacyCurveInventory> Curves,
    IReadOnlyList<string> RecipeReferences);

public sealed record LegacyProductPositionMigrationPreview(
    bool HasLegacyMultiPositionConfig,
    bool CanExecute,
    IReadOnlyList<LegacyStationInventory> Stations,
    IReadOnlyList<string> AffectedStations,
    IReadOnlyList<string> UnsupportedReasons,
    IReadOnlyList<string> ProcessingChecklist,
    string MappingFingerprint)
{
    public int StationCount => Stations.Count;
    public int ProductPositionCount => Stations.Sum(s => s.Positions.Count);
    public int PointCount => Stations.Sum(s => s.Points.Count);
    public int CurveCount => Stations.Sum(s => s.Curves.Count);
}

public sealed record LegacyProductPositionMigrationRequest(
    string BackupPath,
    bool BackupVerified,
    bool MappingVerified,
    bool Confirmed,
    string? MappingFingerprint = null);

public sealed record LegacyProductPositionMigrationResult(
    bool Executed,
    string BackupPath,
    int ConvertedStations,
    int RemovedPositions,
    int RemovedPoints,
    int RemovedCurves,
    IReadOnlyList<string> ConvertedStationCodes,
    IReadOnlyList<string> PausedStationCodes,
    string Message);

/// <summary>
/// 旧多位产品配置的显式迁移：先预览清点，确认备份可恢复与映射核对后再执行。
/// 启动流程只暂停受影响工站，不再自动转换。
/// </summary>
public interface ILegacyProductPositionMigrationService
{
    Task<LegacyProductPositionMigrationPreview> PreviewAsync(CancellationToken cancellationToken = default);

    Task<LegacyProductPositionMigrationResult> ExecuteAsync(
        LegacyProductPositionMigrationRequest request,
        CancellationToken cancellationToken = default);
}
