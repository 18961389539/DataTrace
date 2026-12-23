using DataTrace.Domain.Acquisition;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Collector;

/// <summary>把一次试读/采样结果转换为存档模型：统一设备状态、报警、曲线与产品信息。</summary>
public static class AcquisitionCaptureFactory
{
    public static AcquisitionSample FromTrial(
        Station station,
        StationTrialResult trial,
        bool includeCurves,
        string phase = "")
    {
        var sample = new AcquisitionSample
        {
            At = trial.At,
            Phase = phase,
            PalletCode = trial.PalletCode,
            ElapsedMs = trial.ElapsedMs,
            Error = trial.Error,
            Tags = trial.Tags.Select(t => new AcquisitionTagSnapshot
            {
                Name = t.Name,
                Address = t.Address,
                RawText = t.RawText,
                Display = t.Display,
                NumericValue = t.NumericValue,
                Unit = t.Unit,
                Quality = t.Quality,
                QualityReason = t.QualityReason,
                OutOfLimit = t.OutOfLimit,
                Warning = t.Warning,
                ReadFailed = t.ReadFailed,
                LimitText = t.LimitText
            }).ToList()
        };

        if (includeCurves)
        {
            sample.Curves = trial.Curves.Select(c => new AcquisitionCurveSnapshot
            {
                Code = c.Name,
                Name = c.Name,
                PointCount = c.PointCount,
                Series = c.SeriesValues.Select(pair => new AcquisitionCurveSeriesSnapshot
                {
                    Name = pair.Key,
                    Values = pair.Value.ToArray()
                }).ToList()
            }).ToList();
        }

        return sample;
    }

    public static Dictionary<string, string> BuildDeviceState(
        Station station,
        StationTrialResult? trial,
        AcquisitionSample? sample,
        AcquisitionStrategyConfig config,
        DateTime now)
    {
        var state = new Dictionary<string, string>
        {
            ["工站"] = station.Code,
            ["工站名称"] = station.Name,
            ["采集策略"] = AcquisitionStrategyCatalog.NameOf(config.Kind),
            ["时间"] = now.ToString("yyyy-MM-dd HH:mm:ss.fff"),
            ["启用"] = station.Enabled ? "是" : "否"
        };

        if (sample is not null)
        {
            state["设备状态"] = sample.Error is not null
                ? "通信/读取异常"
                : sample.Tags.Any(t => t.OutOfLimit)
                    ? "异常/不合格"
                    : sample.Tags.Any(t => t.ReadFailed)
                        ? "部分点位读取失败"
                        : "运行正常";
            state["读取耗时(ms)"] = sample.ElapsedMs.ToString();
            if (!string.IsNullOrWhiteSpace(sample.PalletCode))
            {
                state["产品编号/托盘码"] = sample.PalletCode!;
            }

            if (sample.Error is not null)
            {
                state["读取错误"] = sample.Error!;
            }
        }

        if (trial is not null)
        {
            state["有料"] = trial.Occupied switch
            {
                true => "有料",
                false => "空位",
                _ => "未知"
            };
            state["触发地址"] = station.TriggerAddress;
            state["触发值期望"] = station.TriggerValue.ToString();
            state["触发当前值"] = trial.Trigger.Value?.ToString() ?? "";
            state["触发匹配"] = trial.Trigger.Matched ? "是" : "否";
            state["字节序"] = trial.ByteOrder;
            state["读取块数"] = trial.BlockCount.ToString();
            state["读取字数"] = trial.WordCount.ToString();
            state["点位数"] = trial.Tags.Count.ToString();
            state["超限点位数"] = trial.OutOfLimitCount.ToString();
            state["读取失败点位数"] = trial.ReadFailedCount.ToString();
            if (!string.IsNullOrWhiteSpace(trial.CapabilitySummary))
            {
                state["连接能力"] = trial.CapabilitySummary;
            }
        }

        if (station.Curves.Count > 0)
        {
            state["配置曲线数"] = station.Curves.Count(c => c.Enabled).ToString();
        }

        if (!string.IsNullOrWhiteSpace(station.EventIdAddress))
        {
            state["事件号地址"] = station.EventIdAddress;
        }

        return state;
    }

    /// <summary>按工站自定义报警定义与点位超限汇总本次采样命中的报警。</summary>
    public static List<AcquisitionAlarmSnapshot> EvaluateAlarms(Station station, StationTrialResult trial)
    {
        var alarms = new List<AcquisitionAlarmSnapshot>();
        var tagValues = trial.Tags
            .Where(t => !string.IsNullOrWhiteSpace(t.Name))
            .GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var tagById = (station.Tags ?? []).ToDictionary(t => t.Id);

        foreach (var definition in station.Alarms.Where(a => a.Enabled))
        {
            if (definition.TagDefinitionId is not { } tagId || !tagById.TryGetValue(tagId, out var tag))
            {
                continue;
            }

            if (!tagValues.TryGetValue(tag.Name, out var value) || value.NumericValue is not { } numeric || definition.Limit is not { } limit)
            {
                continue;
            }

            var matched = definition.Compare == StationAlarmCompare.Above ? numeric > limit : numeric < limit;
            if (!matched)
            {
                continue;
            }

            alarms.Add(new AcquisitionAlarmSnapshot
            {
                Name = definition.Name,
                Source = "设备报警",
                Description = $"{tag.Name} {(definition.Compare == StationAlarmCompare.Above ? ">" : "<")} {limit:0.###}（当前 {numeric:0.###}）",
                Value = numeric,
                Limit = limit
            });
        }

        foreach (var tag in trial.Tags.Where(t => t.OutOfLimit))
        {
            alarms.Add(new AcquisitionAlarmSnapshot
            {
                Name = $"{tag.Name} 超限",
                Source = "点位超限",
                Description = string.IsNullOrWhiteSpace(tag.LimitText)
                    ? $"点位 {tag.Name} 超出规格（当前 {tag.Display}）"
                    : $"点位 {tag.Name} 超出规格（当前 {tag.Display}；限值 {tag.LimitText}）",
                Value = tag.NumericValue
            });
        }

        return alarms;
    }
}
