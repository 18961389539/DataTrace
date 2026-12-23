using DataTrace.Application.Acquisition;
using DataTrace.Application.Configuration;
using DataTrace.Collector;
using DataTrace.Domain.Acquisition;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Storage;

namespace DataTrace.Tests;

/// <summary>
/// 数据采集策略扩展测试：九种策略配置校验、事件前后环形缓存（前 10 秒/后 5 秒及曲线/报警/产品信息）、
/// 周期/变化/条件/高速/文件/联合/手动采集执行，以及采集记录文件存档。
/// </summary>
public class AcquisitionStrategyTests
{
    private static readonly DateTime T0 = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Local);

    // ---------- 配置与校验 ----------

    [Fact]
    public void Strategy_config_round_trips_all_fields_and_defaults_are_legacy_triggered()
    {
        var config = new AcquisitionStrategyConfig
        {
            Kind = AcquisitionStrategyKind.EventPrePost,
            IntervalMs = 150,
            PreSeconds = 10,
            PostSeconds = 5,
            EventOnAlarm = true,
            EventOnNg = true,
            EventConditionExpression = "压力 > 100",
            IncludeCurves = true,
            IncludeAlarms = true,
            IncludeProductInfo = true,
            LinkedDevices = [new LinkedAcquisitionDevice { StationId = 2, Role = "扫码枪" }],
            Note = "压装 NG 事件前后"
        };

        var json = config.ToJson();
        Assert.True(AcquisitionStrategyConfig.TryParse(json, out var parsed));
        Assert.True(parsed.IsExplicit);
        Assert.Equal(AcquisitionStrategyKind.EventPrePost, parsed.Kind);
        Assert.Equal(150, parsed.IntervalMs);
        Assert.Equal(10, parsed.PreSeconds);
        Assert.Equal(5, parsed.PostSeconds);
        Assert.Equal("压力 > 100", parsed.EventConditionExpression);
        Assert.Equal("扫码枪", Assert.Single(parsed.LinkedDevices).Role);
        Assert.Equal("压装 NG 事件前后", parsed.Note);

        var legacy = new Station { Code = "OP10" };
        Assert.True(AcquisitionStrategyConfig.RequiresPlcTrigger(legacy));
        Assert.False(AcquisitionStrategyConfig.TryParse("", out _));
        Assert.False(AcquisitionStrategyConfig.TryParse("{bad json", out _));

        legacy.AcquisitionStrategyJson = AcquisitionStrategyCatalog.DefaultConfig(AcquisitionStrategyKind.FixedPeriod).ToJson();
        Assert.False(AcquisitionStrategyConfig.RequiresPlcTrigger(legacy));
        Assert.True(AcquisitionStrategyConfig.RequiresPlcTrigger(new Station
        {
            AcquisitionStrategyJson = AcquisitionStrategyCatalog.DefaultConfig(AcquisitionStrategyKind.PlcTriggered).ToJson()
        }));
    }

    [Fact]
    public void Strategy_validation_covers_nine_kinds_and_reports_readable_errors()
    {
        var station = BuildStation("OP10", 1, new TagDefinition { Id = 11, Name = "压力", Source = TagDataSource.Plc });
        station.DataFilePath = "";

        foreach (var kind in Enum.GetValues<AcquisitionStrategyKind>())
        {
            var config = AcquisitionStrategyCatalog.DefaultConfig(kind);
            if (kind == AcquisitionStrategyKind.Conditional)
            {
                config.StartConditionExpression = "压力 > 10";
            }

            if (kind == AcquisitionStrategyKind.FileTriggered)
            {
                station.DataFilePath = @"C:\data\result.json";
                station.Tags.Add(new TagDefinition { Id = 12, Name = "结果", Source = TagDataSource.JsonFile });
            }

            if (kind == AcquisitionStrategyKind.MultiDeviceJoint)
            {
                config.LinkedDevices = [new LinkedAcquisitionDevice { StationId = 2, Role = "扫码枪" }];
            }

            Assert.Empty(config.Validate(station));
        }

        var fixedPeriod = AcquisitionStrategyCatalog.DefaultConfig(AcquisitionStrategyKind.FixedPeriod);
        fixedPeriod.IntervalMs = 1;
        Assert.Contains(fixedPeriod.Validate(station), e => e.Contains("固定周期采集周期"));

        var change = AcquisitionStrategyCatalog.DefaultConfig(AcquisitionStrategyKind.ChangeDriven);
        change.ChangeDeadband = -1;
        Assert.Contains(change.Validate(station), e => e.Contains("死区"));
        change.ChangeDeadband = 0;
        change.DebounceMs = -1;
        Assert.Contains(change.Validate(station), e => e.Contains("抑制间隔"));

        var conditional = AcquisitionStrategyCatalog.DefaultConfig(AcquisitionStrategyKind.Conditional);
        Assert.Contains(conditional.Validate(station), e => e.Contains("启动条件表达式"));
        conditional.StartConditionExpression = "不存在点位 > 1";
        Assert.Contains(conditional.Validate(station), e => e.Contains("表达式无效"));
        conditional.StartConditionExpression = "压力 > 1";
        conditional.StopConditionExpression = "压力 <";
        Assert.Contains(conditional.Validate(station), e => e.Contains("停止条件表达式无效"));
        conditional.StopConditionExpression = "";
        conditional.MaxRecordSeconds = 0;
        Assert.Contains(conditional.Validate(station), e => e.Contains("最长记录时长"));

        var highSpeed = AcquisitionStrategyCatalog.DefaultConfig(AcquisitionStrategyKind.HighSpeedContinuous);
        highSpeed.HighSpeedDurationMs = 10;
        highSpeed.HighSpeedMaxSamples = 0;
        var highSpeedErrors = highSpeed.Validate(station);
        Assert.Contains(highSpeedErrors, e => e.Contains("单次时长"));
        Assert.Contains(highSpeedErrors, e => e.Contains("最大采样点数"));

        var eventConfig = AcquisitionStrategyCatalog.DefaultConfig(AcquisitionStrategyKind.EventPrePost);
        eventConfig.PreSeconds = 0;
        eventConfig.PostSeconds = -1;
        eventConfig.EventConditionExpression = "压力 >";
        var eventErrors = eventConfig.Validate(station);
        Assert.Contains(eventErrors, e => e.Contains("事件发生前保留秒数"));
        Assert.Contains(eventErrors, e => e.Contains("事件发生后保留秒数"));
        Assert.Contains(eventErrors, e => e.Contains("事件触发条件表达式无效"));

        var fileConfig = AcquisitionStrategyCatalog.DefaultConfig(AcquisitionStrategyKind.FileTriggered);
        var noFileStation = BuildStation("OP11", 2, new TagDefinition { Id = 21, Name = "压力", Source = TagDataSource.Plc });
        var fileErrors = fileConfig.Validate(noFileStation);
        Assert.Contains(fileErrors, e => e.Contains("数据文件路径"));
        Assert.Contains(fileErrors, e => e.Contains("文件源点位"));

        var joint = AcquisitionStrategyCatalog.DefaultConfig(AcquisitionStrategyKind.MultiDeviceJoint);
        Assert.Contains(joint.Validate(station), e => e.Contains("至少需要选择一个关联设备"));
        joint.LinkedDevices = [new LinkedAcquisitionDevice { StationId = station.Id, Role = "自身" }];
        Assert.Contains(joint.Validate(station), e => e.Contains("不能是当前工站自身"));
        joint.LinkedDevices =
        [
            new LinkedAcquisitionDevice { StationId = 2, Role = "扫码枪" },
            new LinkedAcquisitionDevice { StationId = 2, Role = "重复" }
        ];
        Assert.Contains(joint.Validate(station), e => e.Contains("重复工站"));

        var manual = AcquisitionStrategyCatalog.DefaultConfig(AcquisitionStrategyKind.Manual);
        Assert.Empty(manual.Validate(station));
        Assert.Equal(9, AcquisitionStrategyCatalog.All.Count);
    }

    // ---------- 事件前后环形缓存 ----------

    [Fact]
    public void Event_buffer_keeps_ten_seconds_before_and_five_seconds_after_with_full_context()
    {
        var buffer = new EventPrePostBuffer(preSeconds: 10, postSeconds: 5, sampleIntervalMs: 1000);
        var triggerAt = T0.AddSeconds(14);
        for (var i = 0; i <= 14; i++)
        {
            buffer.Add(Sample(T0.AddSeconds(i), 1.0), T0.AddSeconds(i));
        }

        var alarms = new List<AcquisitionAlarmSnapshot>
        {
            new() { Name = "压装压力超限", Source = "点位超限", Description = "压力超出规格", Value = 12.5, Limit = 10 }
        };
        var curves = new List<AcquisitionCurveSnapshot>
        {
            new()
            {
                Code = "PRESS",
                Name = "压力位移曲线",
                PointCount = 3,
                Series = [new AcquisitionCurveSeriesSnapshot { Name = "压力", Role = "Y", Values = [1, 2, 3] }]
            }
        };

        Assert.True(buffer.Trigger(triggerAt, new EventTriggerContext(
            "设备 NG：压力 超限",
            ProductCode: "P-20261221-001",
            RecipeModel: "MODEL-A",
            Alarms: alarms,
            Curves: curves,
            DeviceState: new Dictionary<string, string> { ["设备状态"] = "异常/不合格" },
            Metadata: new Dictionary<string, string> { ["触发方式"] = "自动判定" },
            OccurredAt: triggerAt)));
        Assert.True(buffer.HasActiveEvent);
        Assert.False(buffer.Trigger(triggerAt, new EventTriggerContext("重复事件")));

        for (var i = 15; i <= 19; i++)
        {
            buffer.Add(Sample(T0.AddSeconds(i), 2.0), T0.AddSeconds(i));
        }

        Assert.True(buffer.CompleteIfDue(triggerAt.AddSeconds(5)));
        var record = Assert.Single(buffer.DrainCompleted());
        Assert.Equal(AcquisitionStrategyKind.EventPrePost, record.StrategyKind);
        Assert.Equal(10, record.PreSeconds);
        Assert.Equal(5, record.PostSeconds);
        Assert.Equal("设备 NG：压力 超限", record.TriggerReason);
        Assert.Equal("P-20261221-001", record.ProductCode);
        Assert.Equal("MODEL-A", record.RecipeModel);
        Assert.Equal("异常/不合格", record.DeviceState["设备状态"]);
        var alarm = Assert.Single(record.Alarms);
        Assert.Equal("压装压力超限", alarm.Name);
        var curve = Assert.Single(record.Curves);
        Assert.Equal("压力位移曲线", curve.Name);
        Assert.Equal(new[] { 1d, 2d, 3d }, curve.Series[0].Values);

        var pre = record.Samples.Where(s => s.Phase == "异常前").ToList();
        var post = record.Samples.Where(s => s.Phase == "异常后").ToList();
        Assert.Equal(11, pre.Count);
        Assert.Equal(triggerAt.AddSeconds(-10), pre[0].At);
        Assert.All(pre, s => Assert.InRange((triggerAt - s.At).TotalSeconds, 0, 10));
        Assert.Equal(5, post.Count);
        Assert.Equal(triggerAt.AddSeconds(1), post[0].At);
        Assert.Equal(triggerAt.AddSeconds(5), post[^1].At);
        Assert.Equal("11", record.Metadata["事件前样本数"]);
        Assert.Equal("5", record.Metadata["事件后样本数"]);
        Assert.Contains("异常发生前 10 秒", record.Metadata["说明"]);
    }

    [Fact]
    public void Event_buffer_zero_post_finalizes_immediately_and_ring_is_bounded()
    {
        var buffer = new EventPrePostBuffer(preSeconds: 2, postSeconds: 0, sampleIntervalMs: 100, maxPoints: 8);
        for (var i = 0; i < 30; i++)
        {
            buffer.Add(Sample(T0.AddMilliseconds(i * 100), i), T0.AddMilliseconds(i * 100));
        }

        Assert.True(buffer.BufferedCount <= 8);
        var now = T0.AddMilliseconds(2900);
        Assert.True(buffer.Trigger(now, new EventTriggerContext("手动事件", OccurredAt: now)));
        Assert.False(buffer.HasActiveEvent);
        var record = Assert.Single(buffer.DrainCompleted());
        Assert.All(record.Samples, s => Assert.Equal("异常前", s.Phase));
        Assert.All(record.Samples, s => Assert.InRange((now - s.At).TotalSeconds, 0, 2.01));
        Assert.Empty(buffer.DrainCompleted());
    }

    [Fact]
    public void Event_buffer_completes_by_deadline_without_new_samples()
    {
        var buffer = new EventPrePostBuffer(preSeconds: 1, postSeconds: 2, sampleIntervalMs: 100);
        buffer.Add(Sample(T0, 1), T0);
        Assert.True(buffer.Trigger(T0.AddSeconds(1), new EventTriggerContext("报警", OccurredAt: T0.AddSeconds(1))));
        Assert.False(buffer.CompleteIfDue(T0.AddSeconds(2.9)));
        Assert.True(buffer.CompleteIfDue(T0.AddSeconds(3.1)));
        var record = Assert.Single(buffer.DrainCompleted());
        Assert.Equal(T0.AddSeconds(3), record.CompletedAt);
        Assert.DoesNotContain(record.Samples, s => s.Phase == "异常后");
    }

    // ---------- 策略执行 ----------

    [Fact]
    public async Task Fixed_period_captures_each_due_cycle_with_product_recipe_and_device_state()
    {
        var store = new InMemoryAcquisitionCaptureStore();
        var processor = new AcquisitionStrategyProcessor(store);
        var station = BuildStation("OP10", 1, new TagDefinition { Id = 11, Name = "温度", Source = TagDataSource.Plc });
        station.AcquisitionStrategyJson = Config(AcquisitionStrategyKind.FixedPeriod, c => c.IntervalMs = 1000);
        var snapshot = Snapshot(station);
        var readCount = 0;

        Task<StationTrialResult> Read(Station s, CancellationToken ct)
        {
            readCount++;
            var at = T0.AddMilliseconds(readCount == 1 ? 0 : 1000);
            return Task.FromResult(Trial(at, Tag("温度", 25.5, "25.5", "℃"), pallet: "P-001"));
        }

        Assert.NotNull(await processor.TickAsync(station, snapshot, T0, Read));
        Assert.Null(await processor.TickAsync(station, snapshot, T0.AddMilliseconds(500), Read));
        Assert.NotNull(await processor.TickAsync(station, snapshot, T0.AddMilliseconds(1000), Read));
        Assert.Equal(2, readCount);

        var records = await store.ListAsync(station.Id);
        Assert.Equal(2, records.Count);
        var latest = records[0];
        Assert.Equal(AcquisitionStrategyKind.FixedPeriod, latest.StrategyKind);
        Assert.Equal("固定周期采集", latest.TriggerReason);
        Assert.Equal("P-001", latest.ProductCode);
        Assert.Equal("MODEL-A", latest.RecipeModel);
        Assert.Equal("运行正常", latest.DeviceState["设备状态"]);
        var tag = Assert.Single(Assert.Single(latest.Samples).Tags);
        Assert.Equal("温度", tag.Name);
        Assert.Equal(25.5, tag.NumericValue);
        Assert.Equal("℃", tag.Unit);
    }

    [Fact]
    public async Task Change_driven_captures_only_when_value_changes_beyond_deadband()
    {
        var store = new InMemoryAcquisitionCaptureStore();
        var processor = new AcquisitionStrategyProcessor(store);
        var station = BuildStation("OP10", 1, new TagDefinition { Id = 11, Name = "压力", Source = TagDataSource.Plc });
        station.AcquisitionStrategyJson = Config(AcquisitionStrategyKind.ChangeDriven, c =>
        {
            c.IntervalMs = 100;
            c.ChangeDeadband = 0.5;
        });
        var snapshot = Snapshot(station);
        var values = new Queue<double>([10.0, 10.2, 10.8, 10.8, 12.0]);

        Task<StationTrialResult> Read(Station s, CancellationToken ct)
        {
            var value = values.Dequeue();
            return Task.FromResult(Trial(DateTime.Now, Tag("压力", value, value.ToString("0.0"))));
        }

        for (var i = 0; i < 5; i++)
        {
            await processor.TickAsync(station, snapshot, T0.AddMilliseconds(i * 100), Read);
        }

        var records = await store.ListAsync(station.Id);
        Assert.Equal(2, records.Count);
        Assert.All(records, r => Assert.Equal(AcquisitionStrategyKind.ChangeDriven, r.StrategyKind));
        Assert.Contains("数据变化", records[0].TriggerReason);
        Assert.Contains("压力", records[0].TriggerReason);
        Assert.Equal("1", records[0].Metadata["变化点数"]);
        Assert.Equal("1", records[1].Metadata["变化点数"]);
    }

    [Fact]
    public async Task Conditional_captures_samples_from_start_condition_to_stop_condition_and_waits_for_rearm()
    {
        var store = new InMemoryAcquisitionCaptureStore();
        var processor = new AcquisitionStrategyProcessor(store);
        var station = BuildStation("OP10", 1, new TagDefinition { Id = 11, Name = "压力", Source = TagDataSource.Plc });
        station.AcquisitionStrategyJson = Config(AcquisitionStrategyKind.Conditional, c =>
        {
            c.IntervalMs = 100;
            c.StartConditionExpression = "压力 > 10";
            c.StopConditionExpression = "压力 < 5";
            c.MaxRecordSeconds = 10;
        });
        var snapshot = Snapshot(station);
        var values = new Queue<double>([20, 15, 4, 0, 25, 4]);

        Task<StationTrialResult> Read(Station s, CancellationToken ct)
        {
            var value = values.Dequeue();
            return Task.FromResult(Trial(DateTime.Now, Tag("压力", value, value.ToString("0"))));
        }

        // 第一次满足启动条件：开始记录但不立即落库
        Assert.Null(await processor.TickAsync(station, snapshot, T0, Read));
        Assert.Null(await processor.TickAsync(station, snapshot, T0.AddMilliseconds(100), Read));
        var capture = await processor.TickAsync(station, snapshot, T0.AddMilliseconds(200), Read);
        Assert.NotNull(capture);
        Assert.Equal(3, capture!.Samples.Count);
        Assert.Equal(AcquisitionStrategyKind.Conditional, capture.StrategyKind);
        Assert.Contains("条件采集：压力 > 10", capture.TriggerReason);
        Assert.Equal("3", capture.Metadata["样本数"]);

        // 停止后条件恢复（压力回落到 0）才解除等待；下一轮满足启动条件后重新开始记录，直到停止条件命中。
        Assert.Null(await processor.TickAsync(station, snapshot, T0.AddMilliseconds(300), Read));
        Assert.Null(await processor.TickAsync(station, snapshot, T0.AddMilliseconds(400), Read));
        var second = await processor.TickAsync(station, snapshot, T0.AddMilliseconds(500), Read);
        Assert.NotNull(second);
        Assert.Equal(2, second!.Samples.Count);
        Assert.Equal(2, (await store.ListAsync(station.Id)).Count);
    }

    [Fact]
    public async Task High_speed_capture_collects_burst_curves_and_annotates_plc_polling_limit()
    {
        var store = new InMemoryAcquisitionCaptureStore();
        var processor = new AcquisitionStrategyProcessor(store);
        var station = BuildStation("OP10", 1, new TagDefinition { Id = 11, Name = "压力", Source = TagDataSource.Plc });
        station.AcquisitionStrategyJson = Config(AcquisitionStrategyKind.HighSpeedContinuous, c =>
        {
            c.IntervalMs = 20;
            c.HighSpeedDurationMs = 100;
            c.HighSpeedMaxSamples = 100;
            c.IncludeCurves = true;
        });
        var snapshot = Snapshot(station);
        var call = 0;

        Task<StationTrialResult> Read(Station s, CancellationToken ct)
        {
            call++;
            var curve = new StationTrialCurve("压力位移", "D2000", 3, 1, true, "3 点 · 1 序列读齐")
            {
                SeriesValues = new Dictionary<string, double[]> { ["压力"] = [1 + call, 2 + call, 3 + call] }
            };
            return Task.FromResult(Trial(DateTime.Now, [Tag("压力", 10 + call, "10")], curves: [curve]));
        }

        Assert.Null(await processor.TickAsync(station, snapshot, T0, Read));
        for (var i = 1; i <= 5; i++)
        {
            var now = T0.AddMilliseconds(i * 20);
            var capture = await processor.TickAsync(station, snapshot, now, Read);
            if (i < 5)
            {
                Assert.Null(capture);
            }
            else
            {
                Assert.NotNull(capture);
                Assert.Equal(6, capture!.Samples.Count);
                Assert.Equal(AcquisitionStrategyKind.HighSpeedContinuous, capture.StrategyKind);
                Assert.Contains("PLC 网络轮询", capture.AccuracyNote);
                Assert.Contains("PLC 网络轮询", capture.Metadata["精度提示"]);
                var curveSnapshot = Assert.Single(capture.Curves);
                Assert.Equal("压力位移", curveSnapshot.Name);
                Assert.Equal(3, curveSnapshot.Series[0].Values.Length);
                Assert.Equal("6", capture.Metadata["采样点数"]);
                Assert.All(capture.Samples, s => Assert.Single(s.Curves));
            }
        }

        Assert.Equal(6, call);
        Assert.Single(await store.ListAsync(station.Id));
    }

    [Fact]
    public async Task Event_pre_post_captures_ng_with_before_after_samples_alarms_curve_and_product()
    {
        var store = new InMemoryAcquisitionCaptureStore();
        var processor = new AcquisitionStrategyProcessor(store);
        var pressureTag = new TagDefinition { Id = 11, Name = "压力", Source = TagDataSource.Plc };
        var station = BuildStation("OP20", 2, pressureTag);
        station.Alarms.Add(new StationAlarmDefinition
        {
            Id = 1,
            Name = "压装压力报警",
            Enabled = true,
            TagDefinitionId = pressureTag.Id,
            Compare = StationAlarmCompare.Above,
            Limit = 9.5
        });
        station.AcquisitionStrategyJson = Config(AcquisitionStrategyKind.EventPrePost, c =>
        {
            c.IntervalMs = 100;
            c.PreSeconds = 2;
            c.PostSeconds = 1;
            c.EventOnNg = true;
            c.EventOnAlarm = true;
        });
        var snapshot = Snapshot(station);
        var now = T0;

        Task<StationTrialResult> Read(Station s, CancellationToken ct)
        {
            var isNg = now >= T0.AddSeconds(3) && now < T0.AddSeconds(3.1);
            var value = isNg ? 12.0 : 5.0;
            var curve = new StationTrialCurve("压力位移", "D2000", 2, 1, true, "2 点 · 1 序列读齐")
            {
                SeriesValues = new Dictionary<string, double[]> { ["压力"] = [value, value + 1] }
            };
            return Task.FromResult(Trial(now, [Tag("压力", value, value.ToString("0.0"), outOfLimit: isNg)], curves: [curve], pallet: "P-20-001"));
        }

        AcquisitionCaptureRecord? captured = null;
        for (var i = 0; i <= 40; i++)
        {
            now = T0.AddMilliseconds(i * 100);
            if (now == T0.AddSeconds(3))
            {
                // 触发前的采样已经进入环形缓存；先喂满前 3 秒
            }

            var record = await processor.TickAsync(station, snapshot, now, Read);
            if (record is not null && captured is null)
            {
                captured = record;
            }

            if (now >= T0.AddSeconds(4) && captured is not null)
            {
                break;
            }
        }

        Assert.NotNull(captured);
        Assert.Equal(AcquisitionStrategyKind.EventPrePost, captured!.StrategyKind);
        Assert.Contains("设备 NG", captured.TriggerReason);
        Assert.Contains("压装压力报警", captured.TriggerReason);
        Assert.Equal("P-20-001", captured.ProductCode);
        Assert.Equal("MODEL-A", captured.RecipeModel);
        Assert.Equal(2, captured.PreSeconds);
        Assert.Equal(1, captured.PostSeconds);
        Assert.Contains(captured.Alarms, a => a.Name == "压力 超限");
        Assert.Contains(captured.Alarms, a => a.Name == "压装压力报警");
        Assert.Equal("异常/不合格", captured.DeviceState["设备状态"]);
        var pre = captured.Samples.Where(s => s.Phase == "异常前").ToList();
        var post = captured.Samples.Where(s => s.Phase == "异常后").ToList();
        Assert.Equal(21, pre.Count);
        Assert.InRange((captured.TriggeredAt - pre[0].At).TotalSeconds, 1.99, 2.01);
        Assert.Equal(10, post.Count);
        Assert.InRange((post[^1].At - captured.TriggeredAt).TotalSeconds, 0.99, 1.01);
        var curve = Assert.Single(captured.Curves);
        Assert.Equal("压力位移", curve.Name);
        Assert.Equal(2, curve.Series[0].Values.Length);

        // 同一段 NG 持续不会重复触发；只有一条记录落库。
        Assert.Single(await store.ListAsync(station.Id));
    }

    [Fact]
    public async Task File_trigger_waits_for_stability_then_captures_changed_file()
    {
        using var workspace = new TempWorkspace();
        var file = workspace.Path("result", "vision.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "{\"result\":1}");

        var store = new InMemoryAcquisitionCaptureStore();
        var processor = new AcquisitionStrategyProcessor(store);
        var station = BuildStation("AOI", 3, new TagDefinition { Id = 11, Name = "结果", Source = TagDataSource.JsonFile });
        station.DataFilePath = file;
        station.DataFileFormat = DataFileFormat.Json;
        station.DataFileStabilityWindowMs = 200;
        station.DataFileMaxAgeMs = 0;
        station.AcquisitionStrategyJson = Config(AcquisitionStrategyKind.FileTriggered, c => c.IntervalMs = 100);
        var snapshot = Snapshot(station);
        var readCount = 0;

        Task<StationTrialResult> Read(Station s, CancellationToken ct)
        {
            readCount++;
            return Task.FromResult(Trial(DateTime.Now, Tag("结果", 2, "OK")));
        }

        // 首次观测旧文件只建立基线，不触发。
        Assert.Null(await processor.TickAsync(station, snapshot, T0, Read));
        Assert.Equal(0, readCount);

        // 设备覆盖写入新内容（长度变化确保签名变化）。
        await File.WriteAllTextAsync(file, "{\"result\":2,\"id\":\"NEW\"}");
        var changedAt = T0.AddSeconds(1);
        Assert.Null(await processor.TickAsync(station, snapshot, changedAt, Read));
        Assert.Null(await processor.TickAsync(station, snapshot, changedAt.AddMilliseconds(100), Read));
        Assert.Equal(0, readCount);

        var capture = await processor.TickAsync(station, snapshot, changedAt.AddMilliseconds(200), Read);
        Assert.NotNull(capture);
        Assert.Equal(1, readCount);
        Assert.Equal(AcquisitionStrategyKind.FileTriggered, capture!.StrategyKind);
        Assert.Contains("文件触发：vision.json", capture.TriggerReason);
        Assert.Equal(file, capture.Metadata["数据文件"]);
        Assert.Equal(2, Assert.Single(Assert.Single(capture.Samples).Tags).NumericValue);
    }

    [Fact]
    public async Task Multi_device_joint_capture_reads_linked_station_and_records_roles()
    {
        var store = new InMemoryAcquisitionCaptureStore();
        var processor = new AcquisitionStrategyProcessor(store);
        var primary = BuildStation("OP10", 1, new TagDefinition { Id = 11, Name = "压力", Source = TagDataSource.Plc });
        var scanner = BuildStation("SCAN", 2, new TagDefinition { Id = 21, Name = "条码", Source = TagDataSource.Plc });
        primary.AcquisitionStrategyJson = Config(AcquisitionStrategyKind.MultiDeviceJoint, c =>
        {
            c.IntervalMs = 1000;
            c.LinkedDevices = [new LinkedAcquisitionDevice { StationId = scanner.Id, Role = "扫码枪" }];
        });
        var snapshot = Snapshot(primary, scanner);

        Task<StationTrialResult> Read(Station s, CancellationToken ct)
            => Task.FromResult(s.Id == scanner.Id
                ? Trial(DateTime.Now, Tag("条码", 1001, "SN-001"), pallet: "SN-001")
                : Trial(DateTime.Now, Tag("压力", 500, "500"), pallet: "P-100"));

        var capture = await processor.TickAsync(primary, snapshot, T0, Read);
        Assert.NotNull(capture);
        Assert.Equal(AcquisitionStrategyKind.MultiDeviceJoint, capture!.StrategyKind);
        Assert.Equal(2, capture.JointDevices.Count);
        Assert.Equal("主设备", capture.JointDevices[0].Role);
        Assert.Equal("扫码枪", capture.JointDevices[1].Role);
        Assert.Equal("SCAN", capture.JointDevices[1].StationCode);
        Assert.Equal("1001", capture.JointDevices[1].Tags[0].NumericValue?.ToString("0"));
        Assert.Equal("P-100", capture.ProductCode);
        Assert.Equal("2", capture.Metadata["设备数量"]);
    }

    [Fact]
    public async Task Manual_capture_and_manual_event_trigger_work_without_plc_trigger_address()
    {
        var store = new InMemoryAcquisitionCaptureStore();
        var processor = new AcquisitionStrategyProcessor(store);
        var station = BuildStation("LAB", 1, new TagDefinition { Id = 11, Name = "压力", Source = TagDataSource.Plc });
        station.AcquisitionStrategyJson = Config(AcquisitionStrategyKind.Manual);
        var snapshot = Snapshot(station);

        Task<StationTrialResult> Read(Station s, CancellationToken ct)
            => Task.FromResult(Trial(DateTime.Now, Tag("压力", 42, "42")));

        var manual = await processor.CaptureManualAsync(station, snapshot, T0, Read, "实验室点检");
        Assert.True(manual.Ok);
        Assert.NotNull(manual.Capture);
        Assert.Equal(AcquisitionStrategyKind.Manual, manual.Capture!.StrategyKind);
        Assert.Equal("实验室点检", manual.Capture.TriggerReason);
        Assert.Equal("42", Assert.Single(Assert.Single(manual.Capture.Samples).Tags).Display);

        // 事件前后策略 + 异常后 0 秒：手动触发立即完成并保存。
        station.AcquisitionStrategyJson = Config(AcquisitionStrategyKind.EventPrePost, c =>
        {
            c.PreSeconds = 1;
            c.PostSeconds = 0;
            c.IntervalMs = 100;
        });
        var eventOutcome = await processor.TriggerEventAsync(station, snapshot, T0, Read, "现场验证事件");
        Assert.True(eventOutcome.Ok);
        Assert.NotNull(eventOutcome.Capture);
        Assert.Equal("现场验证事件", eventOutcome.Capture!.TriggerReason);
        Assert.Equal(2, (await store.ListAsync(station.Id)).Count);
    }

    // ---------- 文件存档 ----------

    [Fact]
    public async Task File_capture_store_saves_lists_filters_and_reads_records()
    {
        using var workspace = new TempWorkspace();
        var root = workspace.Path("captures");
        var store = new FileAcquisitionCaptureStore(root);
        var first = Record(1, "OP10", T0);
        var second = Record(1, "OP10", T0.AddSeconds(5));
        var other = Record(2, "OP20", T0.AddSeconds(3));
        await store.SaveAsync(first);
        await store.SaveAsync(second);
        await store.SaveAsync(other);

        Assert.True(File.Exists(Path.Combine(root, "station-1", $"{first.CaptureId}.json")));
        var station1 = await store.ListAsync(1, 10);
        Assert.Equal(2, station1.Count);
        Assert.Equal(second.CaptureId, station1[0].CaptureId);
        Assert.Equal(first.CaptureId, station1[1].CaptureId);

        var all = await store.ListAsync(null, 10);
        Assert.Equal(3, all.Count);

        var loaded = await store.GetAsync(first.CaptureId);
        Assert.NotNull(loaded);
        Assert.Equal(first.TriggerReason, loaded!.TriggerReason);
        Assert.Equal("10", loaded.Metadata["前"]);
        Assert.Equal("5", loaded.Metadata["后"]);
        Assert.Null(await store.GetAsync("missing"));
    }

    // ---------- 夹具 ----------

    private static Station BuildStation(string code, int sequence, params TagDefinition[] tags)
    {
        var station = new Station
        {
            Id = sequence,
            Code = code,
            Name = code,
            Sequence = sequence,
            Enabled = true,
            PlcConnectionId = 1,
            TriggerAddress = "D100",
            PalletCodeAddress = "D200",
            Tags = tags.ToList()
        };
        return station;
    }

    private static AppConfigurationSnapshot Snapshot(params Station[] stations) => new()
    {
        Settings = new SystemSettings { CollectEnabled = true, ScanIntervalMs = 100 },
        PlcConnections = [new PlcConnection { Id = 1, Name = "PLC-1", Enabled = true, Brand = PlcBrand.Simulator }],
        Stations = stations,
        ActiveRecipe = new Recipe { Id = 1, Code = "MODEL-A", Name = "型号 A" }
    };

    private static string Config(AcquisitionStrategyKind kind, Action<AcquisitionStrategyConfig>? mutate = null)
    {
        var config = AcquisitionStrategyCatalog.DefaultConfig(kind);
        mutate?.Invoke(config);
        return config.ToJson();
    }

    private static StationTrialTag Tag(
        string name,
        double? value,
        string display,
        string unit = "",
        bool outOfLimit = false) => new(
        name,
        "D100",
        false,
        display,
        display,
        false,
        outOfLimit,
        false,
        outOfLimit ? "0 ~ 9.5" : "")
        {
            NumericValue = value,
            Unit = unit,
            Quality = DataQuality.Normal
        };

    private static StationTrialResult Trial(
        DateTime at,
        StationTrialTag tag,
        string? pallet = null) => Trial(at, [tag], [], pallet);

    private static StationTrialResult Trial(
        DateTime at,
        StationTrialTag[] tags,
        StationTrialCurve[]? curves = null,
        string? pallet = null)
        => new(
            at,
            5,
            1,
            1,
            new StationTrialTrigger("D100", 1, 1, true, null),
            pallet,
            true,
            tags,
            curves ?? [],
            null)
        {
            ByteOrder = "ABCD",
            CapabilitySummary = "模拟器"
        };

    private static AcquisitionSample Sample(DateTime at, double pressure)
        => new()
        {
            At = at,
            Tags = [new AcquisitionTagSnapshot { Name = "压力", NumericValue = pressure, Display = pressure.ToString("0.##") }]
        };

    private static AcquisitionCaptureRecord Record(int stationId, string code, DateTime at)
        => new()
        {
            StationId = stationId,
            StationCode = code,
            StationName = code,
            StrategyKind = AcquisitionStrategyKind.EventPrePost,
            TriggerReason = "压装 NG",
            StartedAt = at.AddSeconds(-10),
            TriggeredAt = at,
            CompletedAt = at.AddSeconds(5),
            Metadata = new Dictionary<string, string> { ["前"] = "10", ["后"] = "5" },
            Samples = [Sample(at.AddSeconds(-10), 1)]
        };
}
