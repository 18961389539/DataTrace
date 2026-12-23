using DataTrace.Application.Configuration;
using DataTrace.Application.Diagnostics;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace DataTrace.Web.Tests;

public sealed class FaultKnowledgeServiceTests
{
    [Fact]
    public async Task Closed_incident_builds_draft_saves_one_case_with_snapshot_links_and_audit()
    {
        await using var harness = new Harness();
        var (closedId, openId) = await harness.SeedIncidentsAsync();

        var incidents = await harness.Service.ListClosedIncidentsAsync();
        Assert.Single(incidents);
        Assert.Equal(closedId, incidents[0].Id);
        Assert.False(incidents[0].HasKnowledgeCase);
        Assert.DoesNotContain(incidents, item => item.Id == openId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.BuildDraftFromIncidentAsync(openId));

        var draft = await harness.Service.BuildDraftFromIncidentAsync(closedId);
        Assert.Equal("上料工站伺服报警 定位偏差超限", draft.Symptom);
        Assert.Contains("ST-01", draft.EquipmentName);
        Assert.Equal(10, draft.StationId);
        Assert.Equal("ST-01", draft.StationCode);
        Assert.Equal("三菱 MC 3E", draft.PlcBrand);
        Assert.Equal("E-ALM-204", draft.AlarmCode);
        Assert.Contains("异常描述：上料轴 2 定位偏差", draft.FaultData);
        Assert.Contains("证据记录（1 条）", draft.FaultData);
        Assert.Equal("机械：同步带松动", draft.RootCause);
        Assert.Equal("张紧同步带并复紧", draft.Solution);
        Assert.Equal(120, draft.HandlingDurationMinutes);
        Assert.Equal("连续 50 件合格", draft.VerificationResult);
        Assert.Contains("TimeoutMs=3000", draft.ConfigChangeRecord);
        Assert.Equal(closedId, draft.SourceIncidentId);
        Assert.Equal("QI-20261222-001", draft.SourceIncidentNumber);
        Assert.Null(draft.ExistingCaseId);
        Assert.Contains(draft.EvidenceLinks, link => link.Url == $"/query/202612/1001");
        Assert.Contains(draft.EvidenceLinks, link => link.Url == $"/quality/incidents/{closedId}");
        Assert.Contains(draft.EvidenceLinks, link => link.Url == "/alarms");

        var saved = await harness.Service.SaveAsync(new FaultKnowledgeCaseRequest
        {
            Symptom = draft.Symptom,
            EquipmentName = draft.EquipmentName,
            StationId = draft.StationId,
            StationCode = draft.StationCode,
            PlcBrand = draft.PlcBrand,
            AlarmCode = draft.AlarmCode,
            FaultData = draft.FaultData,
            RootCause = draft.RootCause,
            Solution = draft.Solution,
            HandlingDurationMinutes = draft.HandlingDurationMinutes,
            VerificationResult = draft.VerificationResult,
            ConfigChangeRecord = draft.ConfigChangeRecord,
            OccurredAt = draft.OccurredAt,
            SourceIncidentId = draft.SourceIncidentId,
            SourceIncidentNumber = draft.SourceIncidentNumber,
            SourceIncidentTitle = draft.SourceIncidentTitle,
            EvidenceLinks = draft.EvidenceLinks
        }, "engineer1");

        Assert.True(saved.Id > 0);
        Assert.StartsWith("FK-20261222-", saved.CaseNumber);
        Assert.True(saved.HasConfigSnapshot);
        Assert.Equal("engineer1", saved.CreatedBy);
        Assert.Equal("engineer1", saved.UpdatedBy);
        Assert.Equal(draft.EvidenceLinks.Count, saved.EvidenceLinks.Count);
        Assert.Contains(harness.Audits, item => item == "engineer1:Create:FaultKnowledgeCase");

        var duplicate = await harness.Service.SaveAsync(new FaultKnowledgeCaseRequest
        {
            Symptom = "重复导入不应新建",
            EquipmentName = "上料工站",
            StationCode = "ST-01",
            RootCause = "x",
            Solution = "y",
            SourceIncidentId = closedId
        }, "engineer2");
        Assert.Equal(saved.Id, duplicate.Id);
        Assert.Equal(saved.CaseNumber, duplicate.CaseNumber);
        Assert.Equal("上料工站伺服报警 定位偏差超限", duplicate.Symptom);
        Assert.Equal(1, harness.Audits.Count(item => item.EndsWith(":Create:FaultKnowledgeCase", StringComparison.Ordinal)));

        var loaded = await harness.Service.GetAsync(saved.Id);
        Assert.NotNull(loaded);
        Assert.Equal(saved.CaseNumber, loaded!.CaseNumber);
        Assert.Equal("张紧同步带并复紧", loaded.Solution);
        Assert.Single(await harness.Service.ListAsync());
        Assert.Single(await harness.Service.ListAsync(new FaultKnowledgeSearchRequest { Keyword = "同步带" }));
        Assert.Empty(await harness.Service.ListAsync(new FaultKnowledgeSearchRequest { Keyword = "不存在的关键字" }));
        var afterLink = await harness.Service.ListClosedIncidentsAsync();
        Assert.True(afterLink[0].HasKnowledgeCase);
        var existingDraft = await harness.Service.BuildDraftFromIncidentAsync(closedId);
        Assert.Equal(saved.Id, existingDraft.ExistingCaseId);
    }

    [Fact]
    public async Task Save_validates_required_fields_and_updates_preserve_case_number_and_snapshot()
    {
        await using var harness = new Harness();

        await Assert.ThrowsAsync<ArgumentException>(() => harness.Service.SaveAsync(new FaultKnowledgeCaseRequest
        {
            Symptom = " ",
            EquipmentName = "设备",
            RootCause = "原因",
            Solution = "方案"
        }, "engineer1"));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Service.SaveAsync(new FaultKnowledgeCaseRequest
        {
            Symptom = "现象",
            EquipmentName = "",
            StationCode = "",
            RootCause = "原因",
            Solution = "方案"
        }, "engineer1"));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Service.SaveAsync(new FaultKnowledgeCaseRequest
        {
            Symptom = "现象",
            EquipmentName = "设备",
            RootCause = "原因",
            Solution = "方案",
            HandlingDurationMinutes = -1
        }, "engineer1"));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Service.SaveAsync(new FaultKnowledgeCaseRequest
        {
            Symptom = "现象",
            EquipmentName = "设备",
            RootCause = "原因",
            Solution = "方案"
        }, " "));

        var created = await harness.Service.SaveAsync(new FaultKnowledgeCaseRequest
        {
            Symptom = "上料工站伺服报警 定位偏差超限",
            EquipmentName = "上料工站",
            StationCode = "ST-01",
            PlcBrand = "三菱 MC 3E",
            AlarmCode = "E-ALM-204",
            RootCause = "同步带松动",
            Solution = "张紧同步带",
            HandlingDurationMinutes = 30,
            EvidenceLinks = [new FaultCaseLink("非法外链", "https://evil.example/x"), new FaultCaseLink("原始记录", "/query/202612/1001")]
        }, "engineer1");
        Assert.Single(created.EvidenceLinks);
        Assert.Equal("/query/202612/1001", created.EvidenceLinks[0].Url);

        harness.Config.Snapshot = BuildSnapshot(
            version: 13,
            revisionId: 9,
            timeoutMs: 3000,
            stationName: "上料工站（改造）",
            tagCount: 3);
        harness.Clock.Now = new DateTime(2026, 12, 22, 11, 30, 0);

        var updated = await harness.Service.SaveAsync(new FaultKnowledgeCaseRequest
        {
            Id = created.Id,
            Symptom = "上料工站伺服报警 定位偏差超限（复现）",
            EquipmentName = "上料工站",
            StationId = 10,
            StationCode = "ST-01",
            PlcBrand = "三菱 MC 3E",
            AlarmCode = "E-ALM-204",
            RootCause = "同步带松动并伴随张紧轮磨损",
            Solution = "更换张紧轮并调整同步带张力",
            HandlingDurationMinutes = 45,
            VerificationResult = "连续 100 件合格"
        }, "engineer2");

        Assert.Equal(created.Id, updated.Id);
        Assert.Equal(created.CaseNumber, updated.CaseNumber);
        Assert.Equal("engineer1", updated.CreatedBy);
        Assert.Equal(created.CreatedAt, updated.CreatedAt);
        Assert.Equal("engineer2", updated.UpdatedBy);
        Assert.Equal(harness.Clock.Now, updated.UpdatedAt);
        Assert.Equal("更换张紧轮并调整同步带张力", updated.Solution);
        Assert.Contains(harness.Audits, item => item == "engineer2:Update:FaultKnowledgeCase");

        var comparison = await harness.Service.CompareConfigAsync(created.Id);
        Assert.NotNull(comparison);
        Assert.True(comparison!.SnapshotAvailable);
        Assert.Equal(12, comparison.CaseConfigVersion);
        Assert.Equal(8, comparison.CaseRevisionId);
        Assert.Equal(13, comparison.CurrentConfigVersion);
        Assert.Equal(9, comparison.CurrentRevisionId);
        var timeout = comparison.Items.Single(item => item.Field == "PLC 通信超时");
        Assert.True(timeout.Changed);
        Assert.Contains("2000", timeout.CaseValue);
        Assert.Contains("3000", timeout.CurrentValue);
        var tags = comparison.Items.Single(item => item.Field == "工站点位数");
        Assert.True(tags.Changed);
        Assert.Equal("2", tags.CaseValue);
        Assert.Equal("3", tags.CurrentValue);
        Assert.True(comparison.Items.Single(item => item.Field == "工站").Changed);
        Assert.False(comparison.Items.Single(item => item.Field == "PLC 合并间隙").Changed);
        Assert.Equal(created.ConfigChangeRecord, comparison.ConfigChangeRecord);
        Assert.Null(await harness.Service.CompareConfigAsync(99999));
    }

    [Fact]
    public async Task Active_alarm_matches_similar_case_and_manual_match_reports_reasons()
    {
        await using var harness = new Harness();
        var saved = await harness.Service.SaveAsync(new FaultKnowledgeCaseRequest
        {
            Symptom = "上料工站伺服报警 定位偏差超限",
            EquipmentName = "上料工站",
            StationId = 10,
            StationCode = "ST-01",
            PlcBrand = "三菱 MC 3E",
            AlarmCode = "E-ALM-204",
            RootCause = "同步带松动",
            Solution = "张紧同步带并复紧",
            HandlingDurationMinutes = 120
        }, "engineer1");

        await using (var db = harness.Factory.CreateDbContext())
        {
            db.AlarmIncidents.Add(new AlarmIncident
            {
                Key = "E-ALM-204",
                Kind = 1,
                Severity = AlarmSeverity.Critical,
                Message = "上料工站伺服报警 定位偏差超限",
                RaisedAt = new DateTime(2026, 12, 22, 11, 0, 0),
                LastOccurredAt = new DateTime(2026, 12, 22, 11, 2, 0),
                OccurrenceCount = 2,
                StationId = 10
            });
            db.AlarmIncidents.Add(new AlarmIncident
            {
                Key = "E-OLD-01",
                Kind = 1,
                Severity = AlarmSeverity.High,
                Message = "已恢复报警",
                RaisedAt = new DateTime(2026, 12, 22, 9, 0, 0),
                ClearedAt = new DateTime(2026, 12, 22, 9, 5, 0),
                StationId = 10
            });
            await db.SaveChangesAsync();
        }

        var active = await harness.Service.MatchActiveAlarmsAsync();
        var alarmMatch = Assert.Single(active);
        Assert.Equal("E-ALM-204", alarmMatch.AlarmCode);
        Assert.Equal("ST-01", alarmMatch.StationCode);
        Assert.Equal(1, alarmMatch.Match.TotalSimilarCases);
        Assert.Equal(saved.Id, alarmMatch.Match.MostSimilar!.Case.Id);
        Assert.Contains(alarmMatch.Match.MostSimilar.MatchReasons, reason => reason.Contains("同工站"));
        Assert.Contains(alarmMatch.Match.MostSimilar.MatchReasons, reason => reason.Contains("同报警代码"));
        Assert.Equal(saved.RootCause, alarmMatch.Match.MostSimilar.Case.RootCause);
        Assert.Equal(saved.Solution, alarmMatch.Match.MostSimilar.Case.Solution);

        var manual = await harness.Service.MatchAsync(new FaultKnowledgeMatchRequest
        {
            Symptom = "伺服报警 定位偏差超限",
            StationCode = "ST-01",
            AlarmCode = "E-ALM-204",
            PlcBrand = "三菱 MC 3E",
            Take = 3
        });
        Assert.Equal(1, manual.TotalSimilarCases);
        Assert.NotNull(manual.MostSimilar);
        Assert.True(manual.MostSimilar!.SimilarityScore >= 0.2);

        var excluded = await harness.Service.MatchAsync(new FaultKnowledgeMatchRequest
        {
            Symptom = "伺服报警 定位偏差超限",
            StationCode = "ST-01",
            AlarmCode = "E-ALM-204",
            ExcludeCaseId = saved.Id
        });
        Assert.Equal(0, excluded.TotalSimilarCases);
        Assert.Null(excluded.MostSimilar);

        var none = await harness.Service.MatchAsync(new FaultKnowledgeMatchRequest
        {
            Symptom = "包装膜张力波动",
            StationCode = "ST-88",
            AlarmCode = "E-PACK-78",
            PlcBrand = "欧姆龙 FINS"
        });
        Assert.Equal(0, none.TotalSimilarCases);
    }

    private static AppConfigurationSnapshot BuildSnapshot(
        int version = 12,
        long revisionId = 8,
        int timeoutMs = 2000,
        string stationName = "上料工站",
        int tagCount = 2)
    {
        var plc = new PlcConnection
        {
            Id = 1,
            Name = "1# PLC",
            Brand = PlcBrand.MitsubishiMc3E,
            Host = "192.168.1.10",
            Port = 5000,
            TimeoutMs = timeoutMs,
            MergeGapWords = 16,
            FloatWordOrder = FloatWordOrder.CDAB,
            StringHighByteFirst = true,
            Enabled = true
        };
        var station = new Station
        {
            Id = 10,
            PlcConnectionId = 1,
            Code = "ST-01",
            Name = stationName,
            Enabled = true
        };
        for (var i = 1; i <= tagCount; i++)
        {
            station.Tags.Add(new TagDefinition { Id = i, StationId = 10, Name = $"T{i}", Address = $"D{100 + i}" });
        }

        station.Alarms.Add(new StationAlarmDefinition { Id = 1, StationId = 10, Name = "伺服报警" });
        station.Curves.Add(new CurveDefinition { Id = 1, StationId = 10, Code = "C1", Name = "压力曲线" });
        return new AppConfigurationSnapshot
        {
            Version = version,
            ConfigurationRevisionId = revisionId,
            PlcConnections = [plc],
            Stations = [station]
        };
    }

    private sealed class MutableClock : TimeProvider
    {
        public DateTime Now { get; set; } = new(2026, 12, 22, 10, 0, 0);

        public override DateTimeOffset GetUtcNow()
            => new DateTimeOffset(DateTime.SpecifyKind(Now, DateTimeKind.Local)).ToUniversalTime();

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Local;
    }

    private sealed class TestFactory(string path) : IDbContextFactory<ConfigDbContext>
    {
        public ConfigDbContext CreateDbContext()
            => new(new DbContextOptionsBuilder<ConfigDbContext>().UseSqlite($"Data Source={path}").Options);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"dt-fault-knowledge-{Guid.NewGuid():N}.db");

        public Harness()
        {
            Factory = new TestFactory(_path);
            using (var db = Factory.CreateDbContext())
            {
                db.Database.EnsureCreated();
            }

            Config = new FakeConfigRepository { Snapshot = BuildSnapshot() };
            Clock = new MutableClock();
            Audit = new Mock<IAuditLogger>();
            Audit.Setup(item => item.WriteAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                    It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(),
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()))
                .Callback<string, string, string, string?, string?, string?, CancellationToken, string, string, string?, string?>(
                    (actor, action, entityType, _, _, _, _, _, _, _, _) => Audits.Add($"{actor}:{action}:{entityType}"))
                .Returns(Task.CompletedTask);
            Audit.Setup(item => item.QueryAsync(
                    It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<int>(),
                    It.IsAny<IReadOnlyList<string>?>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<DateTime?>(),
                    It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                    It.IsAny<long?>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => ((IReadOnlyList<AuditLog>)AuditItems.ToList(), AuditItems.Count));
            Service = new FaultKnowledgeService(Factory, Config, Audit.Object, Clock);
        }

        public TestFactory Factory { get; }
        public FakeConfigRepository Config { get; }
        public MutableClock Clock { get; }
        public Mock<IAuditLogger> Audit { get; }
        public List<string> Audits { get; } = [];
        public List<AuditLog> AuditItems { get; } =
        [
            new AuditLog
            {
                Time = new DateTime(2026, 12, 22, 9, 0, 0),
                UserName = "engineer1",
                Action = "Update",
                EntityType = "Station",
                EntityKey = "ST-01",
                OldValue = "TimeoutMs=2000",
                NewValue = "TimeoutMs=3000"
            }
        ];
        public FaultKnowledgeService Service { get; }

        public async Task<(long ClosedId, long OpenId)> SeedIncidentsAsync()
        {
            await using var db = Factory.CreateDbContext();
            var alarm = new AlarmIncident
            {
                Key = "E-ALM-204",
                Kind = 1,
                Severity = AlarmSeverity.Critical,
                Message = "伺服报警 定位偏差超限",
                RaisedAt = new DateTime(2026, 12, 22, 8, 5, 0),
                OccurrenceCount = 3,
                StationId = 10
            };
            db.AlarmIncidents.Add(alarm);
            await db.SaveChangesAsync();

            var closed = new QualityIncident
            {
                RequestId = Guid.NewGuid(),
                IncidentNumber = "QI-20261222-001",
                Title = "上料工站伺服报警 定位偏差超限",
                Description = "上料轴 2 定位偏差，连续 3 件位置超限。",
                Severity = QualityIncidentSeverity.High,
                Status = QualityIncidentStatus.Closed,
                StationId = 10,
                StationCode = "ST-01",
                SourceAlarmId = alarm.Id,
                CreatedBy = "operator1",
                Owner = "engineer1",
                CreatedAt = new DateTime(2026, 12, 22, 8, 0, 0),
                UpdatedAt = new DateTime(2026, 12, 22, 10, 0, 0),
                ClosedAt = new DateTime(2026, 12, 22, 10, 0, 0),
                ClosedBy = "reviewer1",
                CloseReason = "复核通过，措施有效",
                RootCauseCategory = "机械",
                RootCauseAnalysis = "同步带松动",
                CorrectiveActions = "张紧同步带并复紧",
                VerificationResult = "连续 50 件合格",
                Version = 1
            };
            closed.Evidence.Add(new QualityIncidentEvidence
            {
                MonthKey = "202612",
                RecordId = 1001,
                Purpose = QualityEvidencePurpose.Source,
                SerialNo = "SN-0001",
                StationCode = "ST-01",
                TriggerTime = new DateTime(2026, 12, 22, 8, 3, 0),
                TagSnapshotJson = "[]"
            });
            db.QualityIncidents.Add(closed);

            var open = new QualityIncident
            {
                RequestId = Guid.NewGuid(),
                IncidentNumber = "QI-20261222-002",
                Title = "未关闭异常单",
                Description = "处理中",
                Severity = QualityIncidentSeverity.Medium,
                Status = QualityIncidentStatus.InProgress,
                StationId = 10,
                StationCode = "ST-01",
                CreatedBy = "operator1",
                CreatedAt = new DateTime(2026, 12, 22, 10, 30, 0),
                UpdatedAt = new DateTime(2026, 12, 22, 10, 30, 0),
                Version = 1
            };
            db.QualityIncidents.Add(open);
            await db.SaveChangesAsync();
            return (closed.Id, open.Id);
        }

        public ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            {
                try
                {
                    if (File.Exists(file)) File.Delete(file);
                }
                catch
                {
                    // 临时测试文件清理失败不影响结论。
                }
            }

            return ValueTask.CompletedTask;
        }
    }
}
