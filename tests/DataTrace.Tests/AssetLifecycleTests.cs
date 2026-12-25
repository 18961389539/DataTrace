using DataTrace.Application.Assets;
using DataTrace.Domain.Assets;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Backup;
using DataTrace.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Tests;

public sealed class AssetLifecycleTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly TestDbContextFactory _dbFactory;
    private readonly string _tempRoot;
    private readonly AssetRepository _repository;
    private readonly AssetManagementService _service;

    public AssetLifecycleTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        var options = new DbContextOptionsBuilder<ConfigDbContext>()
            .UseSqlite(_connection)
            .Options;

        using (var db = new ConfigDbContext(options))
        {
            db.Database.EnsureCreated();
        }

        _dbFactory = new TestDbContextFactory(options);
        _tempRoot = Path.Combine(Path.GetTempPath(), $"datatrace-asset-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _repository = new AssetRepository(_dbFactory, new DataRootPaths(_tempRoot, Path.Combine(_tempRoot, "spool")));
        _service = new AssetManagementService(_repository);
    }

    public void Dispose()
    {
        _connection.Dispose();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task UniqueAssetCode_And_FiveLevelHierarchy_WorkAsExpected()
    {
        var lineId = await _service.SaveAssetAsync(new SaveAssetCommand(
            0, "line-01", "总装一线", AssetNodeType.Line, null, null, null, null,
            "", "", "", "", DateTime.Today, null, null, AssetStatus.InService, "A区", "admin", null, "admin"));

        var stationId = await _service.SaveAssetAsync(new SaveAssetCommand(
            0, "ST-01", "压装工站", AssetNodeType.Station, lineId, 1, null, null,
            "", "", "", "", DateTime.Today, null, null, AssetStatus.InService, "A区1号位", "admin", null, "admin"));

        var eqId = await _service.SaveAssetAsync(new SaveAssetCommand(
            0, "EQ-001", "伺服压机", AssetNodeType.Equipment, stationId, 1, 10, null,
            "Bosch", "Rexroth-500", "SN-9988", "v2.1.0", DateTime.Today, null, null, AssetStatus.InService, "ST-01", "eng1", null, "admin"));

        var plcId = await _service.SaveAssetAsync(new SaveAssetCommand(
            0, "PLC-001", "主控 PLC", AssetNodeType.Plc, eqId, 1, 10, null,
            "Siemens", "S7-1500", "SN-PLC-1", "v3.0", DateTime.Today, null, null, AssetStatus.InService, "电柜", "eng1", null, "admin"));

        await _service.SaveAssetAsync(new SaveAssetCommand(
            0, "SEN-001", "压力传感器", AssetNodeType.Sensor, eqId, 1, 10, 5,
            "Kistler", "9321B", "SN-SEN-1", "v1.0", DateTime.Today, null, null, AssetStatus.InService, "压头", "eng1", null, "admin"));

        // 唯一资产编号校验（大小写/空格归一化）
        var dupEx = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SaveAssetAsync(
            new SaveAssetCommand(
                0, " eq-001 ", "重复设备", AssetNodeType.Equipment, stationId, null, null, null,
                "", "", "", "", null, null, null, AssetStatus.InService, "", "", null, "admin")));
        Assert.Contains("EQ-001", dupEx.Message);

        var tree = await _service.GetAssetTreeAsync();
        Assert.Single(tree);
        Assert.Equal("LINE-01", tree[0].Asset.AssetCode);
        Assert.Single(tree[0].Children);
        Assert.Single(tree[0].Children[0].Children);
        Assert.Equal(2, tree[0].Children[0].Children[0].Children.Count);
        Assert.Equal(plcId, tree[0].Children[0].Children[0].Children.First(c => c.Asset.NodeType == AssetNodeType.Plc).Asset.Id);
    }

    [Fact]
    public async Task ReplacePlc_Preserves_Repair_Maintenance_Downtime_And_History()
    {
        var eqId = await _service.SaveAssetAsync(new SaveAssetCommand(
            0, "EQ-PLC-HIST", "拧紧机", AssetNodeType.Equipment, null, 1, 101, null,
            "Atlas", "PF6000", "SN-101", "v1.0", DateTime.Today, null, null, AssetStatus.InService, "ST01", "eng", null, "eng"));

        var repairId = await _service.CreateRepairAsync(new CreateRepairRecordCommand(
            eqId, "拧紧轴通信中断", "PLC 101 报超时", 55, true, DowntimeCategory.UnplannedFault,
            DateTime.UtcNow.AddMinutes(-30), "tech1", "op1"));

        var evidenceBytes = "repair-log-evidence-content"u8.ToArray();
        var att = await _service.AddRepairAttachmentAsync(new AddRepairAttachmentCommand(
            repairId, "plc-diag.txt", "text/plain", evidenceBytes, "ManualUpload", "tech1"));
        Assert.Equal(64, att.Sha256Hash.Length);

        await _service.UpdateRepairAsync(new UpdateRepairRecordCommand(
            repairId, RepairOrderStatus.Closed, "PLC 网口老化", "更换 PLC 模块并复测", "tech1",
            "复测扭矩曲线正常", true, DateTime.UtcNow, "eng1"));

        // 更换 PLC 为 202
        await _service.ReplaceAssetPlcAsync(new ReplaceAssetPlcCommand(
            eqId, 202, "v2.0", "旧 PLC#101 故障退役，切换至 PLC#202", "eng1"));

        // 追加一次地址变更
        await _service.RecordPlcOrStationConfigChangeAsync(
            202, 1, PlcChangeType.AddressChanged,
            "{\"TriggerAddress\":\"D100\"}", "{\"TriggerAddress\":\"D200\"}",
            "调整触发字地址", "eng1");

        var detail = await _service.GetAssetDetailAsync(eqId);
        Assert.NotNull(detail);
        Assert.Equal(202, detail.Asset.PlcConnectionId);
        Assert.Equal("v2.0", detail.Asset.FirmwareVersion);
        Assert.Single(detail.Repairs);
        Assert.Equal(55L, detail.Repairs[0].AlarmIncidentId);
        Assert.NotNull(detail.Repairs[0].DowntimeRecordId);
        Assert.Single(detail.Repairs[0].Attachments);
        Assert.Equal("tech1", detail.Repairs[0].AssignedTo);
        Assert.Equal("eng1", detail.Repairs[0].VerifiedBy);
        Assert.Single(detail.Downtimes);
        Assert.Equal(3, detail.PlcHistory.Count); // InitialBind + PlcReplaced + AddressChanged
    }

    [Fact]
    public async Task MaintenanceReminder_And_CalibrationSync_WorkCorrectly()
    {
        var now = new DateTime(2026, 12, 25, 8, 0, 0, DateTimeKind.Utc);
        var eqId = await _service.SaveAssetAsync(new SaveAssetCommand(
            0, "EQ-CAL-01", "气密测试仪", AssetNodeType.Equipment, null, null, null, null,
            "Cosmo", "LS-1881", "SN-CAL-1", "v1.2", now.AddYears(-1), null, null, AssetStatus.InService, "ST02", "eng", null, "eng"));

        // 计划 3 天后到期，提前 7 天提醒
        await _service.SaveMaintenancePlanAsync(new SaveMaintenancePlanCommand(
            0, eqId, "MP-01", "气密仪滤芯月度点检", MaintenancePlanType.Inspection,
            MaintenanceTriggerMode.CalendarDays, 30, 7, "[]", "op1", true, now.AddDays(3), "eng"));

        // 校准 5 天后到期
        await _service.AddCalibrationAsync(new AddCalibrationRecordCommand(
            eqId, now.AddDays(-360), now.AddDays(5), "CERT-2026-001", "计量院", true, "eng", "年度校准"));

        var refreshed = await _service.RefreshDueRemindersAsync(now);
        Assert.True(refreshed >= 1);

        var reminders = await _service.ListDueRemindersAsync(now);
        Assert.Contains(reminders, r => r.Kind == "点检任务" && r.AssetCode == "EQ-CAL-01" && !r.IsOverdue);
        Assert.Contains(reminders, r => r.Kind == "设备校准" && r.AssetCode == "EQ-CAL-01" && !r.IsOverdue);

        // 验证 TestEquipment 兼容表已同步
        await using var db = await _dbFactory.CreateDbContextAsync();
        var legacy = await db.TestEquipments.FirstOrDefaultAsync(e => e.Code == "EQ-CAL-01");
        Assert.NotNull(legacy);
        Assert.Equal("CERT-2026-001", legacy.CalibrationCertificateNo);
    }

    [Fact]
    public void ReliabilityCalculator_Computes_Mtbf_Mttr_DowntimeCount_And_Availability()
    {
        var start = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = start.AddHours(100); // 6000 min

        var downtimes = new List<DowntimeRecord>
        {
            new()
            {
                AssetId = 1,
                Category = DowntimeCategory.UnplannedFault,
                StartedAt = start.AddHours(10),
                EndedAt = start.AddHours(10).AddMinutes(30)
            },
            new()
            {
                AssetId = 1,
                Category = DowntimeCategory.UnplannedFault,
                StartedAt = start.AddHours(50),
                EndedAt = start.AddHours(51).AddMinutes(30)
            },
            new()
            {
                AssetId = 1,
                Category = DowntimeCategory.PlannedMaintenance,
                StartedAt = start.AddHours(80),
                EndedAt = start.AddHours(81)
            }
        };

        var metrics = AssetReliabilityCalculator.Calculate(1, start, end, downtimes, []);
        Assert.Equal(3, metrics.DowntimeCount);
        Assert.Equal(2, metrics.UnplannedFaultCount);
        Assert.Equal(180, metrics.TotalDowntimeMinutes);
        Assert.Equal(120, metrics.FaultDowntimeMinutes);
        Assert.Equal(60, metrics.MttrMinutes); // 120 / 2
        Assert.Equal(48.5, metrics.MtbfHours); // (6000 - 180)/60 / 2 = 97 / 2 = 48.5
        Assert.Equal(97, metrics.AvailabilityPercent);
    }

    private sealed class TestDbContextFactory(DbContextOptions<ConfigDbContext> options) : IDbContextFactory<ConfigDbContext>
    {
        public ConfigDbContext CreateDbContext() => new(options);
        public Task<ConfigDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ConfigDbContext(options));
    }
}
