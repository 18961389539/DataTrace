using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Plc.Codec;

namespace DataTrace.Web.Services;

public enum TagImportAction
{
    Add = 0,
    Modify = 1,
    Delete = 2,
    Unchanged = 3,
    Conflict = 4
}

public enum TagConflictKind
{
    DuplicateName = 0,
    AddressInvalid = 1,
    AddressDuplicate = 2,
    MemoryOverlap = 3,
    LimitOrTypeInvalid = 4,
    MissingRequired = 5,
    ReferenceBlocked = 6,
    Other = 7
}

/// <summary>结构化冲突条目：包含冲突分类、原因说明、解决建议及可选的自动修复地址。</summary>
public sealed record TagImportConflict(
    TagConflictKind Kind,
    string Reason,
    string Suggestion,
    string? SuggestedAddress = null);

/// <summary>变更前后字段级差异。</summary>
public sealed record TagFieldDiff(string Field, string Before, string After);

/// <summary>大批量导入预览/落库进度。</summary>
public sealed record TagImportProgress(int ProcessedRows, int TotalRows, string Stage);

/// <summary>Excel/CSV 点位导入预览中的一行。</summary>
public sealed record TagImportRow(
    int RowNumber,
    TagImportAction Action,
    string Name,
    TagDefinition? Tag,
    IReadOnlyList<string> Changes,
    IReadOnlyList<string> Conflicts,
    IReadOnlyList<TagImportConflict>? ConflictDetails = null,
    IReadOnlyList<TagFieldDiff>? FieldDiffs = null)
{
    public bool CanApply => Action is TagImportAction.Add or TagImportAction.Modify or TagImportAction.Delete && Conflicts.Count == 0;
}

public sealed class TagImportPreview
{
    public IReadOnlyList<TagImportRow> Rows { get; init; } = [];
    public string? ParseError { get; init; }
    public IReadOnlyList<string> Headers { get; init; } = [];
    public IReadOnlyList<TagColumnMapping> ColumnMappings { get; init; } = [];
    public IReadOnlyList<string> SheetNames { get; init; } = [];
    public string? SelectedSheetName { get; init; }
    public int HeaderRowNumber { get; init; } = 1;
    public int MergedCellCount { get; init; }
    public bool HasUnconfirmedRiskyMappings { get; init; }
    public int AddCount => Rows.Count(r => r.Action == TagImportAction.Add);
    public int ModifyCount => Rows.Count(r => r.Action == TagImportAction.Modify);
    public int DeleteCount => Rows.Count(r => r.Action == TagImportAction.Delete);
    public int UnchangedCount => Rows.Count(r => r.Action == TagImportAction.Unchanged);
    public int ConflictCount => Rows.Count(r => r.Action == TagImportAction.Conflict);
    public bool HasApplicableChanges => Rows.Any(r => r.CanApply && r.Action != TagImportAction.Unchanged) && !HasUnconfirmedRiskyMappings;
    public bool HasBlockingConflicts => ConflictCount > 0;
    public int ModifiedOrChangedCount => Rows.Count(r => r.Action is TagImportAction.Add or TagImportAction.Modify or TagImportAction.Delete);
}

/// <summary>
/// Excel（.xlsx）/CSV 点位导入预览：支持非首行表头识别、合并单元格展开、多工作表切换、
/// 智能字段映射与置信度评估、单位/小数位/用途推荐、内存重叠检测以及改名点位匹配。
/// 只生成预览与候选点位（克隆），不直接写库。
/// </summary>
public static class TagImportService
{
    public static async Task<TagImportPreview> BuildPreviewAsync(
        IReadOnlyList<TagDefinition> existingTags,
        string fileName,
        byte[] content,
        TagImportOptions? options = null,
        IProgress<TagImportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (content is null || content.Length == 0)
        {
            return new TagImportPreview { ParseError = "导入文件为空" };
        }

        progress?.Report(new TagImportProgress(0, 1, "正在解析工作簿…"));
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();

        var table = fileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)
            ? ParseXlsx(content, options?.SheetName)
            : ParseCsv(content);
        if (table.Error is not null)
        {
            return new TagImportPreview
            {
                ParseError = table.Error,
                SheetNames = table.SheetNames ?? [],
                SelectedSheetName = table.SelectedSheetName
            };
        }

        if (table.Rows.Count == 0)
        {
            return new TagImportPreview
            {
                ParseError = "导入文件没有数据行",
                SheetNames = table.SheetNames ?? [],
                SelectedSheetName = table.SelectedSheetName,
                HeaderRowNumber = table.HeaderRowNumber,
                MergedCellCount = table.MergedCellCount
            };
        }

        var total = table.Rows.Count;
        progress?.Report(new TagImportProgress(0, total, $"正在校验 {total} 行点位…"));
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();

        var preview = BuildPreview(
            existingTags,
            table.Headers,
            table.Rows,
            options,
            table.SheetNames,
            table.SelectedSheetName,
            table.HeaderRowNumber,
            table.MergedCellCount);
        progress?.Report(new TagImportProgress(total, total, "预览生成完成"));
        return preview;
    }

    public static TagImportPreview BuildPreview(
        IReadOnlyList<TagDefinition> existingTags,
        string fileName,
        byte[] content,
        TagImportOptions? options = null)
    {
        if (content is null || content.Length == 0)
        {
            return new TagImportPreview { ParseError = "导入文件为空" };
        }

        var table = fileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)
            ? ParseXlsx(content, options?.SheetName)
            : ParseCsv(content);
        if (table.Error is not null)
        {
            return new TagImportPreview
            {
                ParseError = table.Error,
                SheetNames = table.SheetNames ?? [],
                SelectedSheetName = table.SelectedSheetName
            };
        }

        if (table.Rows.Count == 0)
        {
            return new TagImportPreview
            {
                ParseError = "导入文件没有数据行",
                SheetNames = table.SheetNames ?? [],
                SelectedSheetName = table.SelectedSheetName,
                HeaderRowNumber = table.HeaderRowNumber,
                MergedCellCount = table.MergedCellCount
            };
        }

        return BuildPreview(
            existingTags,
            table.Headers,
            table.Rows,
            options,
            table.SheetNames,
            table.SelectedSheetName,
            table.HeaderRowNumber,
            table.MergedCellCount);
    }

    public static TagImportPreview BuildPreview(
        IReadOnlyList<TagDefinition> existingTags,
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<string>> rows)
        => BuildPreview(existingTags, headers, rows, options: null);

    public static TagImportPreview BuildPreview(
        IReadOnlyList<TagDefinition> existingTags,
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<string>> rows,
        TagImportOptions? options,
        IReadOnlyList<string>? sheetNames = null,
        string? selectedSheetName = null,
        int headerRowNumber = 1,
        int mergedCellCount = 0)
    {
        var mappings = TagSmartMapper.MapColumns(headers, rows, options?.ColumnOverrides);
        var canonicalHeaders = mappings.Select(m => m.CanonicalField).ToList();
        var hasUnconfirmedRisky = !(options?.ConfirmLowConfidence ?? false)
                                  && mappings.Any(m => m.RequiresConfirmation);

        if (!canonicalHeaders.Contains("name"))
        {
            return new TagImportPreview
            {
                Headers = headers,
                ColumnMappings = mappings,
                SheetNames = sheetNames ?? [],
                SelectedSheetName = selectedSheetName,
                HeaderRowNumber = headerRowNumber,
                MergedCellCount = mergedCellCount,
                HasUnconfirmedRiskyMappings = hasUnconfirmedRisky,
                ParseError = "导入表头缺少「名称 / 变量名」列（支持中文表头、英文 name/address/datatype 或通过映射下拉框手动指定）"
            };
        }

        var previewRows = new List<TagImportRow>();
        var parsed = new List<(int RowNumber, string Action, TagDefinition Tag, IReadOnlyList<string> ParseErrors)>();
        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var cells = rows[rowIndex];
            if (cells.All(string.IsNullOrWhiteSpace))
            {
                continue;
            }

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var col = 0; col < canonicalHeaders.Count; col++)
            {
                var field = canonicalHeaders[col];
                if (string.IsNullOrEmpty(field))
                {
                    continue;
                }
                values[field] = col < cells.Count ? (cells[col] ?? "").Trim() : "";
            }

            var errors = new List<string>();
            var name = values.GetValueOrDefault("name")?.Trim() ?? "";
            var rowNumber = headerRowNumber + rowIndex + 1;
            var actionText = values.GetValueOrDefault("action")?.Trim() ?? "";
            if (name.Length == 0)
            {
                if (actionText.Length > 0)
                {
                    previewRows.Add(new TagImportRow(rowNumber, TagImportAction.Conflict, "（空名称）", null, [], ["点位名称不能为空"]));
                }

                continue;
            }

            var addressText = values.GetValueOrDefault("address")?.Trim() ?? "";
            var stableKeyText = values.GetValueOrDefault("stablekey")?.Trim() ?? "";
            var existing = existingTags.FirstOrDefault(t => string.Equals(t.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase));
            var renamedFrom = (string?)null;
            if (existing is null && !string.IsNullOrWhiteSpace(stableKeyText) && int.TryParse(stableKeyText, out var stableId))
            {
                existing = existingTags.FirstOrDefault(t => t.Id == stableId);
                if (existing is not null)
                {
                    renamedFrom = existing.Name;
                }
            }
            if (existing is null && !string.IsNullOrWhiteSpace(addressText))
            {
                var addrMatches = existingTags
                    .Where(t => t.Source == TagDataSource.Plc
                                && string.Equals(t.Address?.Trim(), addressText, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (addrMatches.Count == 1)
                {
                    existing = addrMatches[0];
                    renamedFrom = existing.Name;
                }
            }

            if (IsDeleteAction(actionText))
            {
                if (existing is null)
                {
                    previewRows.Add(new TagImportRow(rowNumber, TagImportAction.Conflict, name, null, [], ["待删除的点位不存在"]));
                }
                else
                {
                    previewRows.Add(new TagImportRow(rowNumber, TagImportAction.Delete, name, existing.Clone(), ["删除点位"], []));
                }

                continue;
            }

            var candidate = existing?.Clone() ?? new TagDefinition
            {
                DataType = PlcDataType.Float,
                Scale = 1,
                Offset = 0,
                IsRequired = true,
                Enabled = true,
                PositionIndex = 1,
                Source = TagDataSource.Plc,
                Purpose = TagPurpose.QualityMeasurement,
                ConfigVersion = 1
            };
            candidate.Name = name;
            ApplyColumns(candidate, values, canonicalHeaders, errors);

            if (options?.AutoInferMetadata != false && existing is null)
            {
                TagSmartMapper.InferMetadata(
                    candidate,
                    values.GetValueOrDefault("description"),
                    values.GetValueOrDefault("scale"),
                    values.GetValueOrDefault("lowerlimit"),
                    values.GetValueOrDefault("upperlimit"));
            }

            if (IsExplicitAddAction(actionText) && existing is not null)
            {
                errors.Add("动作=新增，但同名称点位已存在");
            }
            else if (IsModifyAction(actionText) && existing is null)
            {
                errors.Add("动作=修改，但同名称点位不存在");
            }

            var intended = existing is null
                ? TagImportAction.Add
                : HasChanges(existing, candidate)
                    ? TagImportAction.Modify
                    : TagImportAction.Unchanged;
            var changes = existing is null
                ? ["新增点位"]
                : DescribeChanges(existing, candidate).ToList();
            if (renamedFrom is not null && !string.Equals(renamedFrom, candidate.Name, StringComparison.OrdinalIgnoreCase))
            {
                changes.Insert(0, $"按地址/标识匹配改名：{renamedFrom} → {candidate.Name}");
            }
            var fieldDiffs = existing is null
                ? new[] { new TagFieldDiff("点位", "—", $"{candidate.Name} ({candidate.Address})") }
                : BuildFieldDiffs(existing, candidate);
            parsed.Add((rowNumber, intended.ToString(), candidate, errors));
            previewRows.Add(new TagImportRow(rowNumber, intended, name, candidate, changes, errors, FieldDiffs: fieldDiffs));
        }

        // 文件内重名：全部标为冲突。
        var duplicateNames = parsed
            .GroupBy(p => p.Tag.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        previewRows = previewRows.Select(row =>
            duplicateNames.Contains(row.Name)
                ? row with { Action = TagImportAction.Conflict, Conflicts = row.Conflicts.Append("导入文件内点位名称重复").ToList() }
                : row).ToList();

        // 同批次最终候选配置（按行独立校验，避免一个坏行拖垮全部预览）。
        var finalCandidates = previewRows
            .Where(r => r.Action is TagImportAction.Add or TagImportAction.Modify or TagImportAction.Unchanged or TagImportAction.Conflict)
            .Where(r => r.Tag is not null)
            .Select(r => r.Tag!)
            .ToList();
        // 将删除行从现有集合剔除；新增/修改以导入行为准。
        var baseSet = existingTags
            .Where(t => !previewRows.Any(r => r.Action == TagImportAction.Delete && r.Tag?.Id == t.Id))
            .Where(t => !finalCandidates.Any(c => string.Equals(c.Name, t.Name, StringComparison.OrdinalIgnoreCase)
                                                   || c.Id != 0 && c.Id == t.Id))
            .Select(t => t.Clone())
            .ToList();
        var allCandidates = baseSet.Concat(finalCandidates).ToList();
        var graphPlan = CalculatedTagGraph.Build(allCandidates);
        var brand = options?.Brand ?? PlcBrand.MitsubishiMc3E;
        var overlapMap = new Dictionary<TagDefinition, List<string>>(ReferenceEqualityComparer.Instance);
        TagSmartMapper.DetectMemoryOverlaps(brand, allCandidates, overlapMap);

        var resultRows = new List<TagImportRow>();
        foreach (var row in previewRows)
        {
            if (row.Action is TagImportAction.Add or TagImportAction.Modify)
            {
                var conflicts = row.Conflicts.ToList();
                if (row.Tag is { } tag)
                {
                    foreach (var issue in graphPlan.Issues.Where(i =>
                                 string.Equals(i.TagName, tag.Name, StringComparison.OrdinalIgnoreCase)))
                    {
                        conflicts.Add(issue.Message);
                    }

                    ValidateTag(tag, conflicts);
                    if (tag.Source == TagDataSource.Plc
                        && allCandidates.Any(other => !ReferenceEquals(other, tag)
                            && other.Source == TagDataSource.Plc
                            && string.Equals(other.Address?.Trim(), tag.Address?.Trim(), StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrWhiteSpace(tag.Address)))
                    {
                        conflicts.Add($"地址 {tag.Address} 与同工站其他点位重复");
                    }

                    if (overlapMap.TryGetValue(tag, out var overlaps))
                    {
                        conflicts.AddRange(overlaps);
                    }
                }

                var distinct = conflicts.Distinct().ToList();
                resultRows.Add(row with
                {
                    Action = distinct.Count > 0 ? TagImportAction.Conflict : row.Action,
                    Conflicts = distinct,
                    ConflictDetails = distinct.Count > 0 ? ClassifyConflicts(brand, row.Tag, distinct, allCandidates) : []
                });
            }
            else if (row.Action == TagImportAction.Delete)
            {
                // 删除仍被其他点位表达式/条件引用的点位会导致保存后运行期失效，预览阶段直接标冲突。
                var conflicts = row.Conflicts.ToList();
                if (graphPlan.Issues.Any(i => i.Message.Contains($"「{row.Name}」", StringComparison.Ordinal)))
                {
                    conflicts.Add($"点位「{row.Name}」仍被其他点位的表达式或条件采集引用，不能删除");
                }

                var distinct = conflicts.Distinct().ToList();
                resultRows.Add(distinct.Count > 0
                    ? row with
                    {
                        Action = TagImportAction.Conflict,
                        Conflicts = distinct,
                        ConflictDetails = ClassifyConflicts(brand, row.Tag, distinct, allCandidates)
                    }
                    : row);
            }
            else if (row.Conflicts.Count > 0)
            {
                resultRows.Add(row with
                {
                    ConflictDetails = ClassifyConflicts(brand, row.Tag, row.Conflicts, allCandidates)
                });
            }
            else
            {
                resultRows.Add(row);
            }
        }

        return new TagImportPreview
        {
            Headers = headers,
            ColumnMappings = mappings,
            SheetNames = sheetNames ?? [],
            SelectedSheetName = selectedSheetName,
            HeaderRowNumber = headerRowNumber,
            MergedCellCount = mergedCellCount,
            HasUnconfirmedRiskyMappings = hasUnconfirmedRisky,
            Rows = resultRows
        };
    }

    private static void ValidateTag(TagDefinition tag, List<string> conflicts)
    {
        if (TagLimits.From(tag).ConsistencyError() is { } limitError)
        {
            conflicts.Add($"限值矛盾：{limitError}");
        }

        if (TagCalibration.ValidateJson(tag.CalibrationJson) is { } calibrationError)
        {
            conflicts.Add($"多点标定非法：{calibrationError}");
        }

        if (InvalidValueRules.ValidateSpec(tag.InvalidValues) is { } invalidError)
        {
            conflicts.Add($"无效值规则非法：{invalidError}");
        }

        if (!DecimalPrecision.IsValid(tag.RawPrecision) || !DecimalPrecision.IsValid(tag.StoragePrecision)
            || !DecimalPrecision.IsValid(tag.DisplayPrecision))
        {
            conflicts.Add($"小数精度必须在 {DecimalPrecision.MinPlaces}~{DecimalPrecision.MaxPlaces} 位之间");
        }

        if (tag.Source == TagDataSource.Computed)
        {
            if (!IsNumericType(tag.DataType))
            {
                conflicts.Add("计算点位的数据类型必须是数值类型");
            }

            if (string.IsNullOrWhiteSpace(tag.Expression))
            {
                conflicts.Add("计算点位必须填写数学表达式");
            }
        }
        else if (tag.Source == TagDataSource.Plc)
        {
            if (string.IsNullOrWhiteSpace(tag.Address))
            {
                conflicts.Add("PLC 点位地址不能为空");
            }
            else if (!double.IsFinite(tag.Scale) || !double.IsFinite(tag.Offset))
            {
                conflicts.Add("倍率/偏移必须是有限数值");
            }
        }
    }

    private static bool IsNumericType(PlcDataType type) => type is not (PlcDataType.Bool or PlcDataType.String);

    private static IReadOnlyList<TagImportConflict> ClassifyConflicts(
        PlcBrand brand,
        TagDefinition? tag,
        IReadOnlyList<string> conflicts,
        IReadOnlyList<TagDefinition> allCandidates)
    {
        var result = new List<TagImportConflict>(conflicts.Count);
        string? suggestedAddress = null;
        var triedSuggest = false;
        string? GetSuggestedAddress()
        {
            if (!triedSuggest)
            {
                triedSuggest = true;
                if (tag is not null && TagSmartMapper.TrySuggestAddressFix(brand, tag, allCandidates, out var fix))
                {
                    suggestedAddress = fix;
                }
            }
            return suggestedAddress;
        }

        foreach (var reason in conflicts)
        {
            if (reason.Contains("名称重复", StringComparison.Ordinal) || reason.Contains("同名称点位已存在", StringComparison.Ordinal))
            {
                result.Add(new TagImportConflict(TagConflictKind.DuplicateName, reason, "修改点位名称以保证同工站唯一，或将动作改为修改"));
            }
            else if (reason.Contains("地址", StringComparison.Ordinal) && reason.Contains("重复", StringComparison.Ordinal))
            {
                var fix = GetSuggestedAddress();
                result.Add(new TagImportConflict(TagConflictKind.AddressDuplicate, reason,
                    fix is not null ? $"建议改为空闲地址 {fix}" : "请更换为未占用的 PLC 地址", fix));
            }
            else if (reason.Contains("内存地址", StringComparison.Ordinal) && reason.Contains("重叠", StringComparison.Ordinal))
            {
                var fix = GetSuggestedAddress();
                result.Add(new TagImportConflict(TagConflictKind.MemoryOverlap, reason,
                    fix is not null ? $"建议顺延至不重叠地址 {fix}" : "调整起始地址或数据类型长度以消除重叠", fix));
            }
            else if (reason.Contains("地址", StringComparison.Ordinal) || reason.Contains("PLC", StringComparison.Ordinal))
            {
                var fix = GetSuggestedAddress();
                result.Add(new TagImportConflict(TagConflictKind.AddressInvalid, reason,
                    fix is not null ? $"可自动修复为 {fix}" : "请按当前 PLC 品牌地址格式填写合法地址", fix));
            }
            else if (reason.Contains("限值", StringComparison.Ordinal) || reason.Contains("标定", StringComparison.Ordinal)
                     || reason.Contains("无效值", StringComparison.Ordinal) || reason.Contains("精度", StringComparison.Ordinal)
                     || reason.Contains("数据类型", StringComparison.Ordinal) || reason.Contains("倍率", StringComparison.Ordinal))
            {
                result.Add(new TagImportConflict(TagConflictKind.LimitOrTypeInvalid, reason, "修正上下限大小关系、数据类型或数值参数"));
            }
            else if (reason.Contains("不能为空", StringComparison.Ordinal) || reason.Contains("必须填写", StringComparison.Ordinal) || reason.Contains("不存在", StringComparison.Ordinal))
            {
                result.Add(new TagImportConflict(TagConflictKind.MissingRequired, reason, "补全必填字段或核对点位名称"));
            }
            else if (reason.Contains("引用", StringComparison.Ordinal))
            {
                result.Add(new TagImportConflict(TagConflictKind.ReferenceBlocked, reason, "先解除其他计算点位或条件采集的引用后再删除"));
            }
            else
            {
                result.Add(new TagImportConflict(TagConflictKind.Other, reason, "请根据提示修正该行配置"));
            }
        }

        return result;
    }

    private static IReadOnlyList<TagFieldDiff> BuildFieldDiffs(TagDefinition before, TagDefinition after)
    {
        var diffs = new List<TagFieldDiff>();
        void Check(string label, string? b, string? a)
        {
            if (!string.Equals(b ?? "", a ?? "", StringComparison.Ordinal))
            {
                diffs.Add(new TagFieldDiff(label, string.IsNullOrWhiteSpace(b) ? "—" : b, string.IsNullOrWhiteSpace(a) ? "—" : a));
            }
        }

        Check("名称", before.Name, after.Name);
        Check("地址", before.Address, after.Address);
        Check("类型", before.DataType.ToString(), after.DataType.ToString());
        Check("单位", before.Unit, after.Unit);
        Check("倍率", before.Scale.ToString(CultureInfo.InvariantCulture), after.Scale.ToString(CultureInfo.InvariantCulture));
        Check("偏移", before.Offset.ToString(CultureInfo.InvariantCulture), after.Offset.ToString(CultureInfo.InvariantCulture));
        Check("用途", before.Purpose.ToString(), after.Purpose.ToString());
        Check("判定模式", before.EvaluationMode.ToString(), after.EvaluationMode.ToString());
        Check("规格下限", before.LowerLimit?.ToString(CultureInfo.InvariantCulture), after.LowerLimit?.ToString(CultureInfo.InvariantCulture));
        Check("规格上限", before.UpperLimit?.ToString(CultureInfo.InvariantCulture), after.UpperLimit?.ToString(CultureInfo.InvariantCulture));
        Check("预警下限", before.WarningLowerLimit?.ToString(CultureInfo.InvariantCulture), after.WarningLowerLimit?.ToString(CultureInfo.InvariantCulture));
        Check("预警上限", before.WarningUpperLimit?.ToString(CultureInfo.InvariantCulture), after.WarningUpperLimit?.ToString(CultureInfo.InvariantCulture));
        Check("启用", before.Enabled ? "是" : "否", after.Enabled ? "是" : "否");
        return diffs;
    }

    private static bool IsDeleteAction(string text)
        => text.Trim().ToLowerInvariant() is "删除" or "delete" or "remove";

    private static bool IsExplicitAddAction(string text)
        => text.Trim().ToLowerInvariant() is "新增" or "add";

    private static bool IsModifyAction(string text)
        => text.Trim().ToLowerInvariant() is "修改" or "更新" or "modify" or "update";

    private static void ApplyColumns(
        TagDefinition tag,
        IReadOnlyDictionary<string, string> values,
        IReadOnlyList<string> canonicalHeaders,
        List<string> errors)
    {
        bool Has(string key) => canonicalHeaders.Contains(key);
        string? Get(string key) => values.GetValueOrDefault(key);

        var name = Get("name")?.Trim();
        if (!string.IsNullOrWhiteSpace(name))
        {
            tag.Name = name;
        }

        if (Has("source") && !string.IsNullOrWhiteSpace(Get("source")))
        {
            if (TryParseSource(Get("source"), out var source))
            {
                tag.Source = source;
            }
            else
            {
                errors.Add($"无法识别数据来源：{Get("source")}");
            }
        }

        if (Has("address"))
        {
            tag.Address = Get("address")?.Trim() ?? "";
        }

        if (Has("datatype") && !string.IsNullOrWhiteSpace(Get("datatype")))
        {
            if (TryParseDataType(Get("datatype"), out var dataType))
            {
                tag.DataType = dataType;
            }
            else
            {
                errors.Add($"无法识别数据类型：{Get("datatype")}");
            }
        }

        if (Has("length") && TryParseInt(Get("length"), out var length))
        {
            tag.Length = length;
        }

        if (Has("scale") && TryParseDouble(Get("scale"), out var scale))
        {
            tag.Scale = scale;
        }

        if (Has("offset") && TryParseDouble(Get("offset"), out var offset))
        {
            tag.Offset = offset;
        }

        if (Has("unit"))
        {
            var unit = Get("unit")?.Trim();
            tag.Unit = string.IsNullOrWhiteSpace(unit) ? null : unit;
        }

        if (Has("purpose") && !string.IsNullOrWhiteSpace(Get("purpose")))
        {
            if (TryParsePurpose(Get("purpose"), out var purpose))
            {
                tag.Purpose = purpose;
            }
            else
            {
                errors.Add($"无法识别字段用途：{Get("purpose")}");
            }
        }

        if (Has("evaluationmode") && !string.IsNullOrWhiteSpace(Get("evaluationmode")))
        {
            if (Enum.TryParse<TagEvaluationMode>(Get("evaluationmode"), true, out var mode))
            {
                tag.EvaluationMode = mode;
            }
            else
            {
                errors.Add($"无法识别判定模式：{Get("evaluationmode")}");
            }
        }

        if (Has("lowerlimit")) tag.LowerLimit = ParseNullableDouble(Get("lowerlimit"), "规格下限", errors);
        if (Has("upperlimit")) tag.UpperLimit = ParseNullableDouble(Get("upperlimit"), "规格上限", errors);
        if (Has("warninglowerlimit")) tag.WarningLowerLimit = ParseNullableDouble(Get("warninglowerlimit"), "预警下限", errors);
        if (Has("warningupperlimit")) tag.WarningUpperLimit = ParseNullableDouble(Get("warningupperlimit"), "预警上限", errors);
        if (Has("targetvalue")) tag.TargetValue = ParseNullableDouble(Get("targetvalue"), "目标值", errors);
        if (Has("isrequired") && TryParseBool(Get("isrequired"), out var required)) tag.IsRequired = required;
        if (Has("enabled") && TryParseBool(Get("enabled"), out var enabled)) tag.Enabled = enabled;
        if (Has("expression")) tag.Expression = BlankToNull(Get("expression"));
        if (Has("conditionexpression")) tag.ConditionExpression = BlankToNull(Get("conditionexpression"));
        if (Has("calibrationjson")) tag.CalibrationJson = BlankToNull(Get("calibrationjson"));
        if (Has("invalidvalues")) tag.InvalidValues = BlankToNull(Get("invalidvalues"));

        if (Has("rawprecision") && !string.IsNullOrWhiteSpace(Get("rawprecision")))
        {
            tag.RawPrecision = ParseNullableInt(Get("rawprecision"), "原始精度", errors);
        }
        else if (Has("rawprecision"))
        {
            tag.RawPrecision = null;
        }

        if (Has("storageprecision") && !string.IsNullOrWhiteSpace(Get("storageprecision")))
        {
            tag.StoragePrecision = ParseNullableInt(Get("storageprecision"), "存储精度", errors);
        }
        else if (Has("storageprecision"))
        {
            tag.StoragePrecision = null;
        }

        if (Has("displayprecision") && !string.IsNullOrWhiteSpace(Get("displayprecision")))
        {
            tag.DisplayPrecision = ParseNullableInt(Get("displayprecision"), "显示精度", errors);
        }
        else if (Has("displayprecision"))
        {
            tag.DisplayPrecision = null;
        }

        if (tag.Source == TagDataSource.Computed)
        {
            tag.Address = "";
        }
    }

    private static string? BlankToNull(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static int? ParseNullableInt(string? text, string field, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        errors.Add($"{field}不是有效整数：{text}");
        return null;
    }

    private static double? ParseNullableDouble(string? text, string field, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value))
        {
            return value;
        }

        errors.Add($"{field}不是有效数字：{text}");
        return null;
    }

    private static bool TryParseInt(string? text, out int value)
        => int.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private static bool TryParseDouble(string? text, out double value)
        => double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    private static bool TryParseBool(string? text, out bool value)
    {
        var normalized = text?.Trim().ToLowerInvariant();
        switch (normalized)
        {
            case "是" or "true" or "1" or "yes" or "y" or "启用":
                value = true;
                return true;
            case "否" or "false" or "0" or "no" or "n" or "停用":
                value = false;
                return true;
            default:
                value = false;
                return false;
        }
    }

    private static bool TryParseSource(string? text, out TagDataSource source)
    {
        var normalized = text?.Trim().ToLowerInvariant();
        source = normalized switch
        {
            "plc" or "plc寄存器" or "寄存器" or "plc 寄存器" => TagDataSource.Plc,
            "json" or "jsonfile" or "csv" or "文件" or "数据文件" or "文件源" => TagDataSource.JsonFile,
            "计算" or "计算点位" or "computed" or "expression" => TagDataSource.Computed,
            _ => (TagDataSource)(-1)
        };
        return source != (TagDataSource)(-1);
    }

    private static bool TryParsePurpose(string? text, out TagPurpose purpose)
    {
        var normalized = text?.Trim().ToLowerInvariant();
        purpose = normalized switch
        {
            "qualitymeasurement" or "质量测量" or "连续质量测量" or "测量" => TagPurpose.QualityMeasurement,
            "discreteresult" or "离散结果" or "离散" => TagPurpose.DiscreteResult,
            "identity" or "身份追溯" or "身份与追溯" or "身份" => TagPurpose.Identity,
            "diagnostic" or "诊断状态" or "诊断" => TagPurpose.Diagnostic,
            _ => (TagPurpose)(-1)
        };
        return purpose != (TagPurpose)(-1);
    }

    private static bool TryParseDataType(string? text, out PlcDataType dataType)
        => TagSmartMapper.TryParseDataType(text, out dataType);

    private static bool HasChanges(TagDefinition a, TagDefinition b)
    {
        var changes = DescribeChanges(a, b);
        return !(changes.Count == 1 && changes[0] == "无变化");
    }

    private static IReadOnlyList<string> DescribeChanges(TagDefinition before, TagDefinition after)
    {
        var changes = new List<string>();
        void Add(string label, object? left, object? right)
        {
            var l = left?.ToString() ?? "";
            var r = right?.ToString() ?? "";
            if (!string.Equals(l, r, StringComparison.Ordinal))
            {
                changes.Add($"{label}：{l} → {r}");
            }
        }

        Add("名称", before.Name, after.Name);
        Add("来源", before.Source, after.Source);
        Add("地址", before.Address, after.Address);
        Add("数据类型", before.DataType, after.DataType);
        Add("长度", before.Length, after.Length);
        Add("倍率", before.Scale, after.Scale);
        Add("偏移", before.Offset, after.Offset);
        Add("单位", before.Unit, after.Unit);
        Add("用途", before.Purpose, after.Purpose);
        Add("判定模式", before.EvaluationMode, after.EvaluationMode);
        Add("规格下限", before.LowerLimit, after.LowerLimit);
        Add("规格上限", before.UpperLimit, after.UpperLimit);
        Add("预警下限", before.WarningLowerLimit, after.WarningLowerLimit);
        Add("预警上限", before.WarningUpperLimit, after.WarningUpperLimit);
        Add("目标值", before.TargetValue, after.TargetValue);
        Add("必填", before.IsRequired, after.IsRequired);
        Add("启用", before.Enabled, after.Enabled);
        Add("表达式", before.Expression, after.Expression);
        Add("条件采集", before.ConditionExpression, after.ConditionExpression);
        Add("多点标定", before.CalibrationJson, after.CalibrationJson);
        Add("无效值", before.InvalidValues, after.InvalidValues);
        Add("原始精度", before.RawPrecision, after.RawPrecision);
        Add("存储精度", before.StoragePrecision, after.StoragePrecision);
        Add("显示精度", before.DisplayPrecision, after.DisplayPrecision);
        if (changes.Count == 0)
        {
            changes.Add("无变化");
        }

        return changes;
    }

    private sealed record ParsedTable(
        string? Error,
        IReadOnlyList<string> Headers,
        IReadOnlyList<IReadOnlyList<string>> Rows,
        IReadOnlyList<string>? SheetNames = null,
        string? SelectedSheetName = null,
        int HeaderRowNumber = 1,
        int MergedCellCount = 0);

    private sealed record SheetGrid(List<List<string>> Grid, int MergedCellCount)
    {
        public bool HasContent => Grid.Any(row => row.Any(cell => !string.IsNullOrWhiteSpace(cell)));
    }

    private static ParsedTable ParseCsv(byte[] content)
    {
        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false).GetString(content);
        }
        catch (Exception ex)
        {
            return new ParsedTable($"CSV 解码失败：{ex.Message}", [], []);
        }

        text = text.TrimStart('\uFEFF');
        var rows = ParseCsvRows(text);
        if (rows.Count == 0)
        {
            return new ParsedTable("CSV 文件为空", [], []);
        }

        var headerIndex = TagSmartMapper.DetectHeaderRowIndex(rows);
        var headers = rows[headerIndex].Select(c => c.Trim()).ToList();
        return new ParsedTable(null, headers, rows.Skip(headerIndex + 1).ToList(), HeaderRowNumber: headerIndex + 1);
    }

    private static List<List<string>> ParseCsvRows(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        cell.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    cell.Append(ch);
                }
            }
            else if (ch == '"')
            {
                inQuotes = true;
            }
            else if (ch == ',')
            {
                row.Add(cell.ToString());
                cell.Clear();
            }
            else if (ch is '\r' or '\n')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                row.Add(cell.ToString());
                cell.Clear();
                rows.Add(row);
                row = new List<string>();
            }
            else
            {
                cell.Append(ch);
            }
        }

        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            rows.Add(row);
        }

        return rows;
    }

    private static ParsedTable ParseXlsx(byte[] content, string? requestedSheetName = null)
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(content), ZipArchiveMode.Read);
            var sharedStrings = ReadSharedStrings(archive);
            var sheets = DiscoverWorkbookSheets(archive);
            if (sheets.Count == 0)
            {
                return new ParsedTable("xlsx 文件中未找到工作表", [], []);
            }

            var sheetNames = sheets.Select(s => s.Name).ToList();
            var requestedIndex = -1;
            if (!string.IsNullOrWhiteSpace(requestedSheetName))
            {
                requestedIndex = sheets.FindIndex(s => string.Equals(s.Name, requestedSheetName.Trim(), StringComparison.OrdinalIgnoreCase));
                if (requestedIndex < 0)
                {
                    return new ParsedTable($"工作表「{requestedSheetName}」不存在", [], [], sheetNames, requestedSheetName);
                }
            }

            var loaded = new List<(string Name, SheetGrid Data, int HeaderIndex, int Score, bool HasName, bool HasDataRows)>();
            foreach (var sheet in sheets)
            {
                var data = LoadSheetGrid(archive, sheet.EntryPath, sharedStrings);
                var headerIndex = data.Grid.Count == 0 ? -1 : TagSmartMapper.DetectHeaderRowIndex(data.Grid);
                var score = 0;
                var hasName = false;
                if (headerIndex >= 0 && data.Grid.Count > 0)
                {
                    score = TagSmartMapper.EvaluateHeaderRow(data.Grid[headerIndex], out hasName);
                }

                var hasDataRows = headerIndex >= 0
                                  && data.Grid.Skip(headerIndex + 1).Any(r => r.Any(cell => !string.IsNullOrWhiteSpace(cell)));
                loaded.Add((sheet.Name, data, headerIndex, score, hasName, hasDataRows));
            }

            int selectedIndex;
            if (requestedIndex >= 0)
            {
                selectedIndex = requestedIndex;
            }
            else
            {
                // 多工作表默认选第一张带「名称」列且表头可识别的数据表，跳过封面/说明页。
                var preferred = loaded.FindIndex(s => s.HeaderIndex >= 0 && s.Score > 0 && s.HasName && s.HasDataRows);
                if (preferred < 0)
                {
                    preferred = loaded.FindIndex(s => s.Data.HasContent && s.HeaderIndex >= 0 && s.Score > 0);
                }

                if (preferred < 0)
                {
                    preferred = loaded.FindIndex(s => s.Data.HasContent);
                }

                selectedIndex = preferred >= 0 ? preferred : 0;
            }

            var selected = loaded[selectedIndex];
            if (selected.HeaderIndex < 0 || !selected.Data.HasContent)
            {
                return new ParsedTable("xlsx 工作表为空", [], [], sheetNames, selected.Name, 1, selected.Data.MergedCellCount);
            }

            var headers = selected.Data.Grid[selected.HeaderIndex].Select(c => c.Trim()).ToList();
            return new ParsedTable(
                null,
                headers,
                selected.Data.Grid.Skip(selected.HeaderIndex + 1).ToList(),
                sheetNames,
                selected.Name,
                selected.HeaderIndex + 1,
                selected.Data.MergedCellCount);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or System.Xml.XmlException)
        {
            return new ParsedTable($"xlsx 文件解析失败：{ex.Message}", [], []);
        }
    }

    private static List<string> ReadSharedStrings(ZipArchive archive)
    {
        var sharedStrings = new List<string>();
        var sharedEntry = archive.GetEntry("xl/sharedStrings.xml");
        if (sharedEntry is null)
        {
            return sharedStrings;
        }

        using var stream = sharedEntry.Open();
        var doc = XDocument.Load(stream);
        foreach (var si in doc.Descendants().Where(e => e.Name.LocalName == "si"))
        {
            sharedStrings.Add(string.Concat(si.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value)));
        }

        return sharedStrings;
    }

    /// <summary>
    /// 读取单张工作表为网格：保留原始行号（空行不压缩），并展开合并单元格。
    /// 返回网格与展开的合并区域数量。
    /// </summary>
    private static SheetGrid LoadSheetGrid(ZipArchive archive, string entryPath, IReadOnlyList<string> sharedStrings)
    {
        var sheetEntry = archive.GetEntry(entryPath);
        if (sheetEntry is null)
        {
            return new SheetGrid([], 0);
        }

        using var sheetStream = sheetEntry.Open();
        var sheet = XDocument.Load(sheetStream);
        var sparseRows = new Dictionary<int, Dictionary<int, string>>();
        var maxRow = -1;
        var maxCol = 0;
        var fallbackRow = 0;

        foreach (var rowElement in sheet.Descendants().Where(e => e.Name.LocalName == "row"))
        {
            var rowIdx = int.TryParse(rowElement.Attribute("r")?.Value, out var rNum) && rNum > 0
                ? rNum - 1
                : fallbackRow;
            fallbackRow = rowIdx + 1;
            maxRow = Math.Max(maxRow, rowIdx);

            if (!sparseRows.TryGetValue(rowIdx, out var cells))
            {
                cells = new Dictionary<int, string>();
                sparseRows[rowIdx] = cells;
            }

            foreach (var cellElement in rowElement.Descendants().Where(e => e.Name.LocalName == "c"))
            {
                var reference = cellElement.Attribute("r")?.Value ?? "";
                var col = ColumnIndex(reference);
                maxCol = Math.Max(maxCol, col);
                var type = cellElement.Attribute("t")?.Value ?? "";
                var rawValue = cellElement.Descendants().FirstOrDefault(e => e.Name.LocalName == "v")?.Value ?? "";
                string value;
                if (type == "s")
                {
                    value = int.TryParse(rawValue, out var index) && index >= 0 && index < sharedStrings.Count
                        ? sharedStrings[index]
                        : "";
                }
                else if (type == "inlineStr")
                {
                    value = string.Concat(cellElement.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value));
                }
                else if (type == "b")
                {
                    value = rawValue == "1" ? "是" : "否";
                }
                else
                {
                    value = cellElement.Descendants().FirstOrDefault(e => e.Name.LocalName == "t")?.Value ?? rawValue;
                }

                cells[col] = value;
            }
        }

        if (maxRow < 0)
        {
            return new SheetGrid([], 0);
        }

        // 展开合并单元格（仅填充空单元格，保留左上角主值）。
        var mergedCount = 0;
        foreach (var merge in sheet.Descendants().Where(e => e.Name.LocalName == "mergeCell"))
        {
            var rangeRef = merge.Attribute("ref")?.Value;
            if (string.IsNullOrWhiteSpace(rangeRef))
            {
                continue;
            }

            var parts = rangeRef.Split(':');
            if (parts.Length != 2)
            {
                continue;
            }

            var (r1, c1) = ParseCellRef(parts[0]);
            var (r2, c2) = ParseCellRef(parts[1]);
            if (r1 < 0 || c1 < 0 || r2 < r1 || c2 < c1)
            {
                continue;
            }

            var topLeft = sparseRows.TryGetValue(r1, out var firstRow) && firstRow.TryGetValue(c1, out var v)
                ? v
                : "";
            if (string.IsNullOrWhiteSpace(topLeft))
            {
                continue;
            }

            maxRow = Math.Max(maxRow, r2);
            maxCol = Math.Max(maxCol, c2);
            mergedCount++;
            for (var r = r1; r <= r2; r++)
            {
                if (!sparseRows.TryGetValue(r, out var targetRow))
                {
                    targetRow = new Dictionary<int, string>();
                    sparseRows[r] = targetRow;
                }

                for (var c = c1; c <= c2; c++)
                {
                    if (!targetRow.TryGetValue(c, out var existingVal) || string.IsNullOrWhiteSpace(existingVal))
                    {
                        targetRow[c] = topLeft;
                    }
                }
            }
        }

        // 保留空行以维持与 Excel 一致的行号，尾部空行裁掉。
        var grid = new List<List<string>>(maxRow + 1);
        for (var r = 0; r <= maxRow; r++)
        {
            var line = new List<string>(maxCol + 1);
            sparseRows.TryGetValue(r, out var cells);
            for (var c = 0; c <= maxCol; c++)
            {
                line.Add(cells is not null && cells.TryGetValue(c, out var val) ? val : "");
            }

            grid.Add(line);
        }

        while (grid.Count > 0 && grid[^1].All(string.IsNullOrWhiteSpace))
        {
            grid.RemoveAt(grid.Count - 1);
        }

        return new SheetGrid(grid, mergedCount);
    }

    private static List<(string Name, string EntryPath)> DiscoverWorkbookSheets(ZipArchive archive)
    {
        var result = new List<(string Name, string EntryPath)>();
        var workbookEntry = archive.GetEntry("xl/workbook.xml");
        if (workbookEntry is not null)
        {
            var relMap = new Dictionary<string, string>(StringComparer.Ordinal);
            var relsEntry = archive.GetEntry("xl/_rels/workbook.xml.rels");
            if (relsEntry is not null)
            {
                using var relStream = relsEntry.Open();
                var relDoc = XDocument.Load(relStream);
                foreach (var rel in relDoc.Descendants().Where(e => e.Name.LocalName == "Relationship"))
                {
                    var id = rel.Attribute("Id")?.Value;
                    var target = rel.Attribute("Target")?.Value;
                    if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(target))
                    {
                        var clean = target.TrimStart('/');
                        if (!clean.StartsWith("xl/", StringComparison.OrdinalIgnoreCase))
                        {
                            clean = "xl/" + clean;
                        }
                        relMap[id] = clean;
                    }
                }
            }

            using var wbStream = workbookEntry.Open();
            var wbDoc = XDocument.Load(wbStream);
            var sheetIndex = 1;
            foreach (var sheet in wbDoc.Descendants().Where(e => e.Name.LocalName == "sheet"))
            {
                var name = sheet.Attribute("name")?.Value ?? $"Sheet{sheetIndex}";
                var relId = sheet.Attributes().FirstOrDefault(a => a.Name.LocalName == "id")?.Value;
                var path = relId is not null && relMap.TryGetValue(relId, out var mapped)
                    ? mapped
                    : $"xl/worksheets/sheet{sheetIndex}.xml";
                if (archive.GetEntry(path) is not null)
                {
                    result.Add((name, path));
                }
                sheetIndex++;
            }
        }

        if (result.Count == 0)
        {
            var fallback = archive.Entries
                .Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase)
                            && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
                .Select((e, idx) => ($"Sheet{idx + 1}", e.FullName));
            result.AddRange(fallback);
        }

        return result;
    }

    private static (int Row, int Col) ParseCellRef(string cellReference)
    {
        var col = 0;
        var row = 0;
        foreach (var ch in cellReference.Trim())
        {
            if (char.IsLetter(ch))
            {
                col = col * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
            }
            else if (char.IsDigit(ch))
            {
                row = row * 10 + (ch - '0');
            }
        }

        return (row - 1, col - 1);
    }

    private static int ColumnIndex(string cellReference)
    {
        var index = 0;
        foreach (var ch in cellReference)
        {
            if (!char.IsLetter(ch))
            {
                break;
            }

            index = index * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
        }

        return Math.Max(0, index - 1);
    }
}
