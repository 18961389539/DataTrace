using System.Text.Json;
using System.Text.Json.Serialization;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;

namespace DataTrace.Web.Services;

public sealed record CustomStationTemplate(
    string Id,
    string Name,
    string Description,
    string Category,
    PlcBrand SourceBrand,
    int BaseOffset,
    StationTransferItem Station,
    string CreatedBy,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public interface ICustomStationTemplateStore
{
    Task<IReadOnlyList<CustomStationTemplate>> ListAsync(CancellationToken cancellationToken = default);
    Task<CustomStationTemplate> SaveAsync(CustomStationTemplate template, CancellationToken cancellationToken = default);
    Task DeleteAsync(string id, CancellationToken cancellationToken = default);
}

public sealed class FileCustomStationTemplateStore : ICustomStationTemplateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _directory;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public FileCustomStationTemplateStore(string directory)
    {
        _directory = directory;
    }

    public async Task<IReadOnlyList<CustomStationTemplate>> ListAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(_directory))
            {
                return [];
            }

            var items = new List<CustomStationTemplate>();
            foreach (var file in Directory.EnumerateFiles(_directory, "*.json"))
            {
                try
                {
                    var json = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
                    var item = JsonSerializer.Deserialize<CustomStationTemplate>(json, JsonOptions);
                    if (item is not null && !string.IsNullOrWhiteSpace(item.Id))
                    {
                        items.Add(item);
                    }
                }
                catch (Exception)
                {
                    // 忽略损坏的单个模板文件，避免影响其余模板加载。
                }
            }

            return items
                .OrderByDescending(t => t.UpdatedAt)
                .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CustomStationTemplate> SaveAsync(CustomStationTemplate template, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (string.IsNullOrWhiteSpace(template.Name))
        {
            throw new InvalidOperationException("模板名称不能为空");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_directory);
            var now = DateTime.Now;
            var id = string.IsNullOrWhiteSpace(template.Id) ? Guid.NewGuid().ToString("N") : template.Id.Trim();
            var normalized = template with
            {
                Id = id,
                Name = template.Name.Trim(),
                Description = (template.Description ?? "").Trim(),
                Category = string.IsNullOrWhiteSpace(template.Category) ? "自定义" : template.Category.Trim(),
                CreatedAt = template.CreatedAt == default ? now : template.CreatedAt,
                UpdatedAt = now
            };

            var path = Path.Combine(_directory, $"{SanitizeFileName(id)}.json");
            var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
            var json = JsonSerializer.Serialize(normalized, JsonOptions);
            await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, path, overwrite: true);
            return normalized;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = Path.Combine(_directory, $"{SanitizeFileName(id.Trim())}.json");
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string SanitizeFileName(string id)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(id.Where(c => !invalid.Contains(c)).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "template" : cleaned;
    }
}

public sealed class MemoryCustomStationTemplateStore : ICustomStationTemplateStore
{
    private readonly List<CustomStationTemplate> _items = [];
    private readonly object _lock = new();

    public Task<IReadOnlyList<CustomStationTemplate>> ListAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            IReadOnlyList<CustomStationTemplate> copy = _items
                .OrderByDescending(t => t.UpdatedAt)
                .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return Task.FromResult(copy);
        }
    }

    public Task<CustomStationTemplate> SaveAsync(CustomStationTemplate template, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (string.IsNullOrWhiteSpace(template.Name))
        {
            throw new InvalidOperationException("模板名称不能为空");
        }

        lock (_lock)
        {
            var now = DateTime.Now;
            var id = string.IsNullOrWhiteSpace(template.Id) ? Guid.NewGuid().ToString("N") : template.Id.Trim();
            var normalized = template with
            {
                Id = id,
                Name = template.Name.Trim(),
                Description = (template.Description ?? "").Trim(),
                Category = string.IsNullOrWhiteSpace(template.Category) ? "自定义" : template.Category.Trim(),
                CreatedAt = template.CreatedAt == default ? now : template.CreatedAt,
                UpdatedAt = now
            };
            _items.RemoveAll(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
            _items.Add(normalized);
            return Task.FromResult(normalized);
        }
    }

    public Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            _items.RemoveAll(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        return Task.CompletedTask;
    }
}

public static class CustomStationTemplateMapper
{
    public static CustomStationTemplate FromStation(
        Station station,
        PlcConnection? plc,
        string templateName,
        string description,
        string category,
        string actor,
        string? existingId = null)
    {
        ArgumentNullException.ThrowIfNull(station);
        var plcs = plc is null ? (IReadOnlyList<PlcConnection>)[] : [plc];
        var pkg = StationTransferService.BuildPackage([station], plcs, actor);
        var item = pkg.Stations[0];
        var brand = plc?.Brand ?? PlcBrand.MitsubishiMc3E;
        var baseOffset = EstimateBaseOffset(station, brand);
        var now = DateTime.Now;

        return new CustomStationTemplate(
            Id: string.IsNullOrWhiteSpace(existingId) ? Guid.NewGuid().ToString("N") : existingId,
            Name: templateName.Trim(),
            Description: description?.Trim() ?? "",
            Category: string.IsNullOrWhiteSpace(category) ? "自定义" : category.Trim(),
            SourceBrand: brand,
            BaseOffset: baseOffset,
            Station: item,
            CreatedBy: string.IsNullOrWhiteSpace(actor) ? "system" : actor.Trim(),
            CreatedAt: now,
            UpdatedAt: now);
    }

    public static StationBlueprint ToBlueprint(
        CustomStationTemplate template,
        PlcConnection targetPlc,
        string code,
        string name,
        int sequence,
        int targetBaseOffset)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(targetPlc);

        var source = MaterializeSourceStation(template.Station, targetPlc.Id);
        var offsetDelta = targetBaseOffset - template.BaseOffset;
        return StationBlueprintBuilder.CloneForCopy(
            source,
            targetPlc,
            code,
            name,
            sequence,
            offsetDelta,
            resetLineRoles: true);
    }

    public static string ExportJson(IReadOnlyList<CustomStationTemplate> templates)
    {
        ArgumentNullException.ThrowIfNull(templates);
        return JsonSerializer.Serialize(templates, TransferJsonOptions);
    }

    public static IReadOnlyList<CustomStationTemplate> ImportJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidOperationException("模板文件内容为空");
        }

        var trimmed = json.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        List<CustomStationTemplate>? parsed;
        try
        {
            if (trimmed.StartsWith('['))
            {
                parsed = JsonSerializer.Deserialize<List<CustomStationTemplate>>(trimmed, TransferJsonOptions);
            }
            else
            {
                var single = JsonSerializer.Deserialize<CustomStationTemplate>(trimmed, TransferJsonOptions);
                parsed = single is null ? null : [single];
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"模板 JSON 解析失败：{ex.Message}", ex);
        }

        if (parsed is null || parsed.Count == 0)
        {
            throw new InvalidOperationException("未在文件中找到有效的自定义模板");
        }

        foreach (var tpl in parsed)
        {
            if (string.IsNullOrWhiteSpace(tpl.Name) || tpl.Station is null)
            {
                throw new InvalidOperationException("模板缺少必要字段（名称或工站结构）");
            }
        }

        return parsed;
    }

    private static readonly JsonSerializerOptions TransferJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static int EstimateBaseOffset(Station station, PlcBrand brand)
    {
        if (!string.IsNullOrWhiteSpace(station.TriggerAddress)
            && PlcAddressValidator.TryValidateBitOrWord(brand, station.TriggerAddress, out var parsed, out _)
            && parsed.Offset >= 0)
        {
            return parsed.Offset;
        }

        return PlcAddressDefaults.HandshakeBase;
    }

    private static Station MaterializeSourceStation(StationTransferItem item, int plcConnectionId)
    {
        var station = new Station
        {
            Id = 0,
            PlcConnectionId = plcConnectionId,
            Code = item.Code,
            Name = item.Name,
            Sequence = item.Sequence,
            IsFirstStation = item.IsFirstStation,
            IsLastStation = item.IsLastStation,
            Enabled = item.Enabled,
            TriggerAddress = item.TriggerAddress,
            TriggerValue = item.TriggerValue,
            DeviceStateAddress = item.DeviceStateAddress,
            DeviceStateMapJson = item.DeviceStateMapJson ?? "",
            EventIdAddress = item.EventIdAddress,
            ConfirmationRequestAddress = item.ConfirmationRequestAddress,
            ConfirmationAckAddress = item.ConfirmationAckAddress,
            PalletCodeAddress = item.PalletCodeAddress,
            PalletCodeLength = item.PalletCodeLength > 0 ? item.PalletCodeLength : 16,
            PalletCodeDataType = item.PalletCodeDataType,
            PositionCount = item.PositionCount > 0 ? item.PositionCount : 1,
            DataFilePath = item.DataFilePath,
            DataFileFormat = item.DataFileFormat,
            DataFileEventField = item.DataFileEventField,
            DataFileStabilityWindowMs = item.DataFileStabilityWindowMs,
            DataFileMaxAgeMs = item.DataFileMaxAgeMs,
            AcquisitionStrategyJson = item.AcquisitionStrategyJson,
            Positions = (item.Positions ?? [])
                .Select(p => new ProductPositionDefinition
                {
                    Index = p.Index > 0 ? p.Index : 1,
                    Name = string.IsNullOrWhiteSpace(p.Name) ? "产品" : p.Name,
                    OccupiedAddress = p.OccupiedAddress
                })
                .ToList()
        };

        var tagId = 1;
        var tagIdByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in item.Tags ?? [])
        {
            var id = tagId++;
            tagIdByName[t.Name] = id;
            station.Tags.Add(new TagDefinition
            {
                Id = id,
                Name = t.Name,
                Address = t.Address,
                DataType = t.DataType,
                Length = t.Length,
                Scale = t.Scale,
                Offset = t.Offset,
                Unit = t.Unit,
                Purpose = t.Purpose,
                LowerLimit = t.LowerLimit,
                UpperLimit = t.UpperLimit,
                WarningLowerLimit = t.WarningLowerLimit,
                WarningUpperLimit = t.WarningUpperLimit,
                TargetValue = t.TargetValue,
                EvaluationMode = t.EvaluationMode,
                MatchValue = t.MatchValue,
                MatchSetJson = t.MatchSetJson,
                StatusCodeMapJson = t.StatusCodeMapJson,
                IsRequired = t.IsRequired,
                PositionIndex = t.PositionIndex > 0 ? t.PositionIndex : 1,
                Enabled = t.Enabled,
                Source = t.Source,
                Expression = t.Expression,
                ConditionExpression = t.ConditionExpression,
                CalibrationJson = t.CalibrationJson,
                InvalidValues = t.InvalidValues,
                RawPrecision = t.RawPrecision,
                StoragePrecision = t.StoragePrecision,
                DisplayPrecision = t.DisplayPrecision,
                SpcRuleMask = t.SpcRuleMask,
                ConfigVersion = 1
            });
        }

        foreach (var c in item.Curves ?? [])
        {
            station.Curves.Add(new CurveDefinition
            {
                Code = c.Code,
                Name = c.Name,
                PointCount = c.PointCount,
                PositionIndex = c.PositionIndex > 0 ? c.PositionIndex : 1,
                Enabled = c.Enabled,
                Series = (c.Series ?? []).Select(sr => new CurveSeries
                {
                    Role = sr.Role,
                    Name = sr.Name,
                    StartAddress = sr.StartAddress,
                    DataType = sr.DataType,
                    Scale = sr.Scale,
                    Offset = sr.Offset,
                    Unit = sr.Unit
                }).ToList(),
                Criteria = (c.Criteria ?? []).Select(cr => new CurveCriterion
                {
                    SeriesName = cr.SeriesName,
                    Enabled = cr.Enabled,
                    PeakMin = cr.PeakMin,
                    PeakMax = cr.PeakMax,
                    MeanMin = cr.MeanMin,
                    MeanMax = cr.MeanMax,
                    AreaMin = cr.AreaMin,
                    AreaMax = cr.AreaMax,
                    RiseSlopeMin = cr.RiseSlopeMin,
                    RiseSlopeMax = cr.RiseSlopeMax,
                    HoldSlopeMin = cr.HoldSlopeMin,
                    HoldSlopeMax = cr.HoldSlopeMax,
                    FallRatioMax = cr.FallRatioMax,
                    MaxStepMax = cr.MaxStepMax,
                    StdDevMax = cr.StdDevMax,
                    OscillationMax = cr.OscillationMax
                }).ToList()
            });
        }

        foreach (var a in item.Alarms ?? [])
        {
            int? linkedTagId = null;
            if (!string.IsNullOrWhiteSpace(a.TagName) && tagIdByName.TryGetValue(a.TagName, out var tid))
            {
                linkedTagId = tid;
            }

            station.Alarms.Add(new StationAlarmDefinition
            {
                Name = a.Name,
                Enabled = a.Enabled,
                PlcAddress = a.PlcAddress,
                TriggerWhenTrue = a.TriggerWhenTrue,
                Severity = a.Severity,
                TagDefinitionId = linkedTagId,
                Compare = a.Compare,
                Limit = a.Limit,
                SampleIntervalMs = a.SampleIntervalMs > 0 ? a.SampleIntervalMs : 2000,
                Remark = a.Remark
            });
        }

        return station;
    }
}
