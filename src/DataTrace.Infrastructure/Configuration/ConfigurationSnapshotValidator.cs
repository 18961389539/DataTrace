using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.Validation;
using DataTrace.Plc.Addresses;

namespace DataTrace.Infrastructure.Configuration;

/// <summary>
/// 完整配置快照的发布前/草稿校验：设置边界、外键关系、唯一性、地址合法性、限值自洽。
/// 与修订落库校验同源，供配置预览把问题提前展示在保存按钮之前。
/// </summary>
public static class ConfigurationSnapshotValidator
{
    public static IReadOnlyList<string> Validate(AppConfigurationSnapshot snapshot)
    {
        var errors = new List<string>();
        if (snapshot is null)
        {
            errors.Add("配置快照为空");
            return errors;
        }

        if (snapshot.Settings is null)
        {
            errors.Add("缺少系统设置");
        }
        else if (SettingsLimits.Error(snapshot.Settings) is { } settingsError)
        {
            errors.Add($"系统设置无效：{settingsError}");
        }

        if (snapshot.PlcConnections is null)
        {
            errors.Add("缺少 PLC 连接列表");
        }

        if (snapshot.Stations is null)
        {
            errors.Add("缺少工站列表");
        }

        if (snapshot.Recipes is null)
        {
            errors.Add("缺少产品型号列表");
        }

        if (errors.Count > 0) return errors;

        var plcs = snapshot.PlcConnections ?? [];
        var stations = snapshot.Stations ?? [];
        var recipes = snapshot.Recipes ?? [];
        if (plcs.Any(x => x is null) || stations.Any(x => x is null) || recipes.Any(x => x is null))
        {
            errors.Add("配置快照包含空实体");
            return errors;
        }

        AddDuplicates(plcs.Select(x => x.Id), "PLC 主键", errors);
        AddDuplicates(stations.Select(x => x.Id), "工站主键", errors);
        AddDuplicates(recipes.Select(x => x.Id), "型号主键", errors);
        AddDuplicates(plcs.Select(x => (x.Name ?? "").Trim().ToUpperInvariant()), "PLC 名称", errors);
        AddDuplicates(stations.Select(x => (x.Code ?? "").Trim().ToUpperInvariant()), "工站编码", errors);
        AddDuplicates(recipes.Select(x => (x.Code ?? "").Trim().ToUpperInvariant()), "型号编码", errors);

        var plcById = new Dictionary<int, PlcConnection>();
        foreach (var plc in plcs)
        {
            if (!plcById.TryAdd(plc.Id, plc))
                errors.Add($"PLC 主键 {plc.Id} 重复");
            if (string.IsNullOrWhiteSpace(plc.Name))
                errors.Add($"PLC #{plc.Id} 缺少名称");
        }

        var tagIds = new HashSet<int>();
        foreach (var station in stations)
        {
            foreach (var tag in station.Tags ?? [])
            {
                if (!tagIds.Add(tag.Id))
                    errors.Add($"点位主键 {tag.Id} 重复");
            }
        }

        foreach (var station in stations)
        {
            if (string.IsNullOrWhiteSpace(station.Code))
                errors.Add($"工站 #{station.Id} 缺少编码");
            if (!plcById.TryGetValue(station.PlcConnectionId, out var plc))
            {
                errors.Add($"工站 {station.Code} 引用不存在的 PLC {station.PlcConnectionId}");
                continue;
            }

            if (StationConfigLimits.TriggerValueError(station.TriggerValue) is { } triggerError)
                errors.Add($"工站 {station.Code}：{triggerError}");
            if (StationConfigLimits.PalletCodeLengthError(station.PalletCodeLength) is { } lengthError)
                errors.Add($"工站 {station.Code}：{lengthError}");
            ValidateAddress(plc.Brand, station.TriggerAddress, $"工站 {station.Code} 触发地址", errors);
            ValidateAddress(plc.Brand, station.PalletCodeAddress, $"工站 {station.Code} 托盘码地址", errors);

            AddDuplicates((station.Tags ?? []).Select(x => x.Id), $"工站 {station.Code} 点位主键", errors);
            AddDuplicates((station.Alarms ?? []).Select(x => x.Id), $"工站 {station.Code} 报警主键", errors);
            AddDuplicates((station.Curves ?? []).Select(x => x.Id), $"工站 {station.Code} 曲线主键", errors);
            AddDuplicates((station.Positions ?? []).Select(x => x.Id), $"工站 {station.Code} 产品位置主键", errors);

            foreach (var position in station.Positions ?? [])
            {
                if (position.StationId != station.Id)
                    errors.Add($"工站 {station.Code} 的产品位置外键无效");
            }

            foreach (var tag in station.Tags ?? [])
            {
                if (tag.StationId != station.Id)
                    errors.Add($"点位 {tag.Name} 的工站外键与所属工站不一致");
                if (string.IsNullOrWhiteSpace(tag.Name))
                    errors.Add($"工站 {station.Code} 存在未命名点位");
                if (tag.Source == TagDataSource.Plc)
                    ValidateAddress(plc.Brand, tag.Address, $"点位 {station.Code}/{tag.Name}", errors);
                if (TagLimits.From(tag).ConsistencyError() is { } limitError)
                    errors.Add($"点位 {station.Code}/{tag.Name} 的限值互相矛盾：{limitError}");
            }

            foreach (var alarm in station.Alarms ?? [])
            {
                if (alarm.StationId != station.Id)
                    errors.Add($"报警 {alarm.Name} 的工站外键与所属工站不一致");
                if (string.IsNullOrWhiteSpace(alarm.Name))
                    errors.Add($"工站 {station.Code} 存在未命名报警");
                if (alarm.TagDefinitionId is { } alarmTagId && !tagIds.Contains(alarmTagId))
                    errors.Add($"报警 {station.Code}/{alarm.Name} 引用了不存在的点位");
                if (alarm.TagDefinitionId is not null && alarm.Limit is null)
                    errors.Add($"报警 {station.Code}/{alarm.Name} 已关联点位但未填写限值");
            }

            foreach (var curve in station.Curves ?? [])
            {
                if (curve.StationId != station.Id)
                    errors.Add($"曲线 {curve.Code} 的工站外键无效");
                if (string.IsNullOrWhiteSpace(curve.Code))
                    errors.Add($"工站 {station.Code} 存在未命名编码的曲线");
                if (StationConfigLimits.PointCountError(curve.PointCount) is { } pointError)
                    errors.Add($"曲线 {curve.Code}：{pointError}");
                AddDuplicates((curve.Series ?? []).Select(x => x.Id), $"曲线 {curve.Code} 序列主键", errors);
                AddDuplicates((curve.Criteria ?? []).Select(x => x.Id), $"曲线 {curve.Code} 判据主键", errors);
                foreach (var series in curve.Series ?? [])
                {
                    if (series.CurveDefinitionId != curve.Id)
                        errors.Add($"曲线 {curve.Code} 的序列 {series.Name} 外键无效");
                    ValidateAddress(plc.Brand, series.StartAddress, $"曲线 {curve.Code}/{series.Name}", errors);
                }

                if (curve.Criteria is not null && curve.Criteria.Any(x => x.CurveDefinitionId != curve.Id))
                    errors.Add($"曲线 {curve.Code} 的判据外键无效");
            }
        }

        var tagById = stations.SelectMany(s => s.Tags ?? []).GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());
        foreach (var recipe in recipes)
        {
            AddDuplicates((recipe.Limits ?? []).Select(x => x.Id), $"型号 {recipe.Code} 限值主键", errors);
            AddDuplicates((recipe.Limits ?? []).Select(x => x.TagId), $"型号 {recipe.Code} 点位限值", errors);
            foreach (var limit in recipe.Limits ?? [])
            {
                if (limit.RecipeId != recipe.Id)
                    errors.Add($"型号 {recipe.Code} 的限值行外键无效");
                if (!tagById.TryGetValue(limit.TagId, out var tag))
                {
                    errors.Add($"型号 {recipe.Code} 的限值行引用了不存在的点位 {limit.TagId}");
                    continue;
                }

                if (TagLimits.From(tag).Override(TagLimits.From(limit)).ConsistencyError() is { } error)
                    errors.Add($"型号 {recipe.Code} 点位 {tag.Name} 的限值覆盖互相矛盾：{error}");
            }
        }

        if (snapshot.Settings?.ActiveRecipeId is { } activeRecipeId
            && !recipes.Any(x => x.Id == activeRecipeId && x.Enabled))
        {
            errors.Add($"当前生效型号 {activeRecipeId} 不存在或已停用");
        }

        return errors;
    }

    public static void ThrowIfInvalid(AppConfigurationSnapshot snapshot, string subject)
    {
        var errors = Validate(snapshot);
        if (errors.Count > 0)
            throw new InvalidDataException($"{subject}校验失败：{string.Join("；", errors)}");
    }

    private static void AddDuplicates<T>(IEnumerable<T> values, string subject, List<string> errors)
    {
        if (values.GroupBy(x => x).Any(group => group.Count() > 1))
            errors.Add($"{subject}存在重复值");
    }

    private static void ValidateAddress(PlcBrand brand, string? address, string subject, List<string> errors)
    {
        if (!PlcAddressValidator.TryValidate(brand, address, out var error))
            errors.Add($"{subject}无效：{error}");
    }
}
