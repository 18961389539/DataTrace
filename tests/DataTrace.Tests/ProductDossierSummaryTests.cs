using System.Globalization;
using DataTrace.Application.Traceability;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Tests;

public sealed class ProductDossierSummaryTests
{
    private static readonly DateTime T0 = new(2026, 12, 23, 10, 0, 0, DateTimeKind.Local);

    private static ProductMeasurementItem Measurement(
        double? value,
        double? lower,
        double? upper,
        string stationCode = "ST030",
        string stationName = "压装",
        string tagName = "压力",
        string unit = "kN",
        bool outOfLimit = true) => new(
        "202612", 1001, 101, stationCode, stationName, T0, tagName, unit, value, null,
        lower, upper, outOfLimit, false, outOfLimit ? "NG" : "OK", "型号覆盖", "r1", "Normal", null);

    private static ProductStationHistoryItem History(
        string code,
        string name,
        int sequence,
        long recordId,
        Judgement judgement = Judgement.Ng,
        short resultCode = ResultCodes.QualityRejected,
        int outOfLimit = 1) => new(
        "202612", recordId, 101, sequence, code, name, sequence,
        T0.AddMinutes(sequence), T0.AddMinutes(sequence).AddSeconds(2), 2000,
        resultCode, resultCode == ResultCodes.Success ? "成功" : "质量不合格",
        judgement, "R01", null, 1, outOfLimit, 1);

    private static ProductDigitalDossier Dossier(
        Judgement final = Judgement.Ng,
        int reworkCount = 0,
        int retestCount = 0,
        IReadOnlyList<ProductStationHistoryItem>? history = null,
        IReadOnlyList<ProductMeasurementItem>? measurements = null,
        IReadOnlyList<ProductCurveItem>? curves = null,
        IReadOnlyList<ProductReworkRecord>? reworks = null,
        IReadOnlyList<MesUploadItem>? mes = null,
        IReadOnlyList<ProductAlarmItem>? alarms = null) => new()
        {
            SerialNo = "SN-001",
            BasicInfo = new ProductBasicInfo(
            "SN-001", "R01", "标准型号", "WO-01", "A100", ["PLT-01"], T0, T0.AddMinutes(10), 1, 2, "已完成",
            new ProductJudgementSummary(final, final, reworkCount, retestCount, [], "")),
            StationHistory = history ?? [],
            Measurements = measurements ?? [],
            Curves = curves ?? [],
            Attachments = [],
            Anomalies = [],
            Alarms = alarms ?? [],
            QualityIncidents = [],
            ReworkRecords = reworks ?? [],
            MesUploads = mes ?? [],
            Genealogy = [],
            ProcessSnapshots = [],
            Equipment = [],
            GeneratedAt = T0.AddHours(1)
        };

    [Fact]
    public void Summary_matches_the_requested_first_screen_fields()
    {
        var dossier = Dossier(
            history:
            [
                History("ST010", "上料", 1, 1000, Judgement.Ok, ResultCodes.Success, 0),
                History("ST030", "压装", 3, 1001)
            ],
            measurements: [Measurement(21.36, 0, 20)],
            curves:
            [
                new ProductCurveItem("202612", 1001, 101, "ST030", "压装", T0, 1, "PRESS", "压力位移曲线",
                    200, "curves/202612/1001.dtcurve", 4096, [])
            ],
            reworks:
            [
                new ProductReworkRecord
                {
                    Id = 1, ProductSerialNo = "SN-001", Kind = ProductReworkKind.Rework,
                    StationCode = "ST030", Reason = "压装压力超限", Operator = "admin",
                    OccurredAt = T0.AddMinutes(20), Result = ProductReworkResult.Pending
                }
            ],
            mes:
            [
                new MesUploadItem(1, "202612", 101, "EV-1", "SN-001", "PLT-01", "ST030", "session",
                    MesOutboxStatus.Booked, "已入账", 0, T0, T0, null, "RCPT-001")
            ]);

        var summary = ProductDossierSummaryBuilder.Build(dossier);

        Assert.Equal(Judgement.Ng, summary.FinalJudgement);
        Assert.Equal("NG", summary.FinalConclusionText);
        Assert.Equal("🔴 NG", summary.FinalConclusionBadge);
        Assert.Equal("ST030", summary.FirstAbnormalStationCode);
        Assert.Equal("压装", summary.FirstAbnormalStationName);
        Assert.Equal("ST030 压装", summary.FirstAbnormalStationText);
        Assert.Equal("压装压力超过上限", summary.AbnormalReason);
        Assert.Equal("21.36 kN", summary.ActualValueText);
        Assert.Equal("规格上限", summary.LimitLabel);
        Assert.Equal("20.00 kN", summary.LimitValueText);
        Assert.Equal("6.8%", summary.ExceedRatioText);
        Assert.Equal("待返工", summary.ReworkStatusText);
        Assert.Equal("已入账", summary.MesStatusText);
        Assert.Equal("查看异常曲线", summary.SuggestedActionText);
        Assert.Equal("#dossier-curves", summary.SuggestedActionHref);
        Assert.Equal("202612", summary.AbnormalMonthKey);
        Assert.Equal(1001, summary.AbnormalRecordId);
    }

    [Fact]
    public void Summary_reports_lower_limit_violation_and_pending_retest()
    {
        var dossier = Dossier(
            history: [History("ST050", "气密", 5, 2001)],
            measurements: [Measurement(0.8, 1, 2, "ST050", "气密", "泄漏量", "kPa")],
            reworks:
            [
                new ProductReworkRecord
                {
                    Id = 2, ProductSerialNo = "SN-001", Kind = ProductReworkKind.Retest,
                    StationCode = "ST050", Reason = "复测", Operator = "admin",
                    OccurredAt = T0.AddMinutes(30), Result = ProductReworkResult.Pending
                }
            ]);

        var summary = ProductDossierSummaryBuilder.Build(dossier);

        Assert.Equal("ST050 气密", summary.FirstAbnormalStationText);
        Assert.Equal("气密泄漏量低于下限", summary.AbnormalReason);
        Assert.Equal("0.80 kPa", summary.ActualValueText);
        Assert.Equal("规格下限", summary.LimitLabel);
        Assert.Equal("1.00 kPa", summary.LimitValueText);
        Assert.Equal("20.0%", summary.ExceedRatioText);
        Assert.Equal("待复测", summary.ReworkStatusText);
        Assert.Equal("查看原始测量数据", summary.SuggestedActionText);
        Assert.Equal("#dossier-measurements", summary.SuggestedActionHref);
    }

    [Fact]
    public void Summary_handles_ok_product_without_abnormal_measurement()
    {
        var dossier = Dossier(
            final: Judgement.Ok,
            history: [History("ST010", "上料", 1, 3001, Judgement.Ok, ResultCodes.Success, 0)],
            measurements: [Measurement(10.0, 8, 12, "ST010", "上料", "尺寸", "mm", outOfLimit: false)],
            mes:
            [
                new MesUploadItem(1, "202612", 101, "EV-2", "SN-001", "PLT-01", "ST010", "session",
                    MesOutboxStatus.DeadLetter, "死信", 3, T0, T0, "timeout", null)
            ]);

        var summary = ProductDossierSummaryBuilder.Build(dossier);

        Assert.Equal("OK", summary.FinalConclusionText);
        Assert.Equal("🟢 OK", summary.FinalConclusionBadge);
        Assert.Equal("—", summary.FirstAbnormalStationText);
        Assert.Equal("无异常", summary.AbnormalReason);
        Assert.Equal("—", summary.ActualValueText);
        Assert.Equal("—", summary.ExceedRatioText);
        Assert.Equal("无需返工", summary.ReworkStatusText);
        Assert.Equal("上传失败", summary.MesStatusText);
        Assert.Equal("查看工站履历", summary.SuggestedActionText);
        Assert.Equal("#dossier-history", summary.SuggestedActionHref);
    }
}
