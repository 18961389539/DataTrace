using DataTrace.Application.Traceability;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Tests;

public class ProductTraceIntegrityTests
{
    private static ProductDigitalDossier CreateBaseDossier(
        IReadOnlyList<ProductStationHistoryItem>? history = null,
        IReadOnlyList<ProductSessionRoute>? routes = null,
        IReadOnlyList<TraceAnomaly>? anomalies = null,
        IReadOnlyList<ProductCurveItem>? curves = null,
        IReadOnlyList<ProductAttachmentItem>? attachments = null,
        IReadOnlyList<MesUploadItem>? mesUploads = null,
        IReadOnlyList<ProductGenealogyBinding>? genealogy = null,
        IReadOnlyList<ProductReworkRecord>? reworks = null)
    {
        var t0 = new DateTime(2026, 12, 25, 10, 0, 0);
        history ??=
        [
            new("202612", 101, 1, 1, "ST010", "上料", 10, t0, t0.AddSeconds(2), 2000, 1, "成功", Judgement.Ok, "R1", null, 3, 0, 1, "首轮"),
            new("202612", 102, 1, 2, "ST020", "压装", 20, t0.AddSeconds(10), t0.AddSeconds(12), 2000, 1, "成功", Judgement.Ok, "R1", null, 4, 0, 0, "首轮")
        ];
        routes ??=
        [
            new ProductSessionRoute(
                "202612",
                1,
                "配置快照",
                true,
                [
                    new(1, "ST010", "上料", 10, TraceStationStatus.Visited, 1, "已过站"),
                    new(2, "ST020", "压装", 20, TraceStationStatus.Visited, 1, "已过站")
                ],
                anomalies ?? [])
        ];

        return new ProductDigitalDossier
        {
            SerialNo = "SN-20261225-001",
            BasicInfo = new ProductBasicInfo(
                "SN-20261225-001",
                "R1",
                "标准型号",
                "WO-01",
                "M1",
                ["P-01"],
                t0,
                t0.AddSeconds(20),
                1,
                history.Count,
                "已完成",
                new ProductJudgementSummary(Judgement.Ok, Judgement.Ok, reworks?.Count ?? 0, 0, [], "合格")),
            StationHistory = history,
            Measurements = [],
            Curves = curves ?? [new("202612", 101, 1, "ST010", "上料", t0, 1, "C1", "压力曲线", 100, "curves/c1.bin", 1024, [])],
            Attachments = attachments ?? [],
            Anomalies = anomalies ?? [],
            Alarms = [],
            QualityIncidents = [],
            ReworkRecords = reworks ?? [],
            MesUploads = mesUploads ?? [new(1, "202612", 1, "EVT-MES-1", "SN-20261225-001", "P-01", "ST020", "Finish", MesOutboxStatus.Sent, "已同步", 1, t0, t0, null, "RCPT-1")],
            Genealogy = genealogy ?? [],
            ProcessSnapshots = [],
            Equipment = [],
            SessionRoutes = routes
        };
    }

    [Fact]
    public void Complete_Dossier_Scores_100_And_Explains_Final_Ok_Coverage()
    {
        var dossier = CreateBaseDossier();
        var score = ProductTraceIntegrityScorer.Evaluate(dossier);

        Assert.Equal(100, score.OverallScore);
        Assert.Equal("A · 完整", score.Grade);
        Assert.Equal(1.0, score.RouteCompletionRate);
        Assert.Equal(2, score.JudgedStationCount);
        Assert.Equal(0, score.CollectOnlyStationCount);
        Assert.Empty(score.MissingStations);
        Assert.Empty(score.DuplicateStations);
        Assert.Contains("最终 OK 覆盖 2/2 道工序", score.CoverageStatement);
        Assert.Contains("ST010", score.CoverageStatement);
        Assert.Contains("ST020", score.CoverageStatement);
        Assert.Empty(score.Issues);
    }

    [Fact]
    public void Missing_Station_CollectOnly_BrokenLink_And_DuplicateBinding_Locate_Exact_Events()
    {
        var t0 = new DateTime(2026, 12, 25, 10, 0, 0);
        var history = new List<ProductStationHistoryItem>
        {
            new("202612", 201, 2, 1, "ST010", "上料", 10, t0, t0.AddSeconds(1), 1000, 1, "成功", Judgement.None, "R1", null, 2, 0, 1, "返工前"),
            new("202612", 202, 2, 1, "ST010", "上料", 10, t0.AddSeconds(5), t0.AddSeconds(6), 1000, 1, "成功", Judgement.None, "R1", null, 2, 0, 0, "返工后")
        };
        var anomalies = new List<TraceAnomaly>
        {
            new(TraceAnomalyKind.MissingStation, "ST020", "压装", "漏站：缺少 ST020 压装记录", "202612", 2),
            new(TraceAnomalyKind.DuplicateStation, "ST010", "上料", "重复过站：ST010 出现 2 次", "202612", 2)
        };
        var routes = new List<ProductSessionRoute>
        {
            new("202612", 2, "配置快照", true,
            [
                new(1, "ST010", "上料", 10, TraceStationStatus.Visited, 2, "重复过站"),
                new(2, "ST020", "压装", 20, TraceStationStatus.Missing, 0, "漏站：缺少 ST020 压装记录")
            ], anomalies)
        };
        var genealogy = new List<ProductGenealogyBinding>
        {
            new()
            {
                Id = 501, ProductSerialNo = "SN-20261225-001", ComponentSerialNo = "", ComponentBatchNo = "",
                ComponentName = "密封圈", StationCode = "ST010", IsActive = true,
                MonthKey = "202612", CollectRecordId = 201, EventIdentity = "EVT-BIND-501"
            },
            new()
            {
                Id = 502, ProductSerialNo = "SN-20261225-001", ComponentSerialNo = "PART-999", ComponentBatchNo = "B1",
                ComponentName = "轴承", StationCode = "ST010", IsActive = true,
                MonthKey = "202612", CollectRecordId = 201, EventIdentity = "EVT-BIND-502"
            },
            new()
            {
                Id = 503, ProductSerialNo = "SN-20261225-001", ComponentSerialNo = "PART-999", ComponentBatchNo = "B1",
                ComponentName = "轴承", StationCode = "ST010", IsActive = true,
                MonthKey = "202612", CollectRecordId = 202, EventIdentity = "EVT-BIND-503"
            }
        };
        var mesUploads = new List<MesUploadItem>
        {
            new(88, "202612", 2, "EVT-MES-88", "SN-20261225-001", "P-01", "ST010", "Start", MesOutboxStatus.DeadLetter, "失败", 3, t0, t0, "HTTP 500", null)
        };

        var dossier = CreateBaseDossier(
            history: history,
            routes: routes,
            anomalies: anomalies,
            curves: [],
            mesUploads: mesUploads,
            genealogy: genealogy);

        var score = ProductTraceIntegrityScorer.Evaluate(dossier);

        Assert.True(score.OverallScore < 60);
        Assert.Equal(0, score.JudgedStationCount);
        Assert.Equal(1, score.CollectOnlyStationCount);
        Assert.Contains("ST020", score.MissingStations);
        Assert.Contains("ST010", score.DuplicateStations);

        Assert.Contains(score.Issues, i => i.Category == "缺失工站" && i.StationCode == "ST020" && i.SessionId == 2);
        Assert.Contains(score.Issues, i => i.Category == "仅采集未判定" && i.StationCode == "ST010" && i.RecordId == 202);
        Assert.Contains(score.Issues, i => i.Category == "重复采集" && i.StationCode == "ST010" && i.RecordId == 201);
        Assert.Contains(score.Issues, i => i.Category == "断链" && i.BindingId == 501 && i.EventIdentity == "EVT-BIND-501");
        Assert.Contains(score.Issues, i => i.Category == "重复绑定" && i.BindingId == 503 && i.EventIdentity == "EVT-BIND-503");
        Assert.Contains(score.Issues, i => i.Category == "MES未同步" && i.EventIdentity == "EVT-MES-88");
    }
}
