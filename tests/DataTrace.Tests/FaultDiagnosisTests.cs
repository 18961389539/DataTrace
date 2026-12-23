using DataTrace.Application.Diagnostics;

namespace DataTrace.Tests;

/// <summary>
/// 故障诊断规则引擎：判定次序、证据措辞与误报抑制。
/// </summary>
/// <remarks>
/// 这一层是纯函数（喂事实、得结论），所以测试不需要起任何现场环境。
/// 重点覆盖三件事：
/// 1) 决策树的次序 —— 最早异常的那一段必须当主方向；
/// 2) 证据句必须带数字，且数字来自事实本身；
/// 3) 没有样本时不能当成异常（否则停机的产线会被报成"通信变慢"）。
/// </remarks>
public class FaultDiagnosisTests
{
    private static readonly DiagnosticRuleEngine Engine = new();

    [Fact]
    public void Healthy_snapshot_reports_every_stage_normal()
    {
        var evaluation = Engine.Evaluate(Snapshot());

        Assert.Null(evaluation.PrimaryStage);
        Assert.True(evaluation.IsHealthy);
        Assert.Equal(5, evaluation.Checks.Count);
        Assert.All(evaluation.Checks, check => Assert.Equal(FaultStageStatus.Normal, check.Status));
        Assert.Empty(evaluation.Findings);
    }

    [Fact]
    public void Communication_failure_wins_over_downstream_stages()
    {
        // 通信断了，读取必然失败、落库也会积压 —— 主方向必须是通信。
        var evaluation = Engine.Evaluate(Snapshot() with
        {
            Plc = Snapshot().Plc with { TimeoutCount = 16, FailureCount = 20, TotalRequests = 100 },
            Read = Snapshot().Read with { PlcReadFailures = 9 },
            Persistence = Snapshot().Persistence with { RuntimeDbWriteFailures = 3 }
        });

        Assert.Equal(FaultStage.PlcCommunication, evaluation.PrimaryStage);
    }

    [Fact]
    public void Handshake_failure_is_primary_when_communication_is_fine()
    {
        var evaluation = Engine.Evaluate(Snapshot() with
        {
            Handshake = Snapshot().Handshake with { TriggerDetectionFailures = 4 }
        });

        Assert.Equal(FaultStage.PlcHandshake, evaluation.PrimaryStage);
        Assert.Contains(evaluation.Findings, finding => finding.RuleId == "handshake-trigger");
    }

    [Fact]
    public void Read_failure_is_primary_when_earlier_stages_are_clean()
    {
        var evaluation = Engine.Evaluate(Snapshot() with
        {
            Read = Snapshot().Read with { PlcReadFailures = 2, ProtocolErrors = 1 }
        });

        Assert.Equal(FaultStage.DataRead, evaluation.PrimaryStage);
        // 地址/类型不合法要给出更具体的动作，而不是笼统的"检查读取"。
        var protocolFinding = Assert.Single(evaluation.Findings, finding => finding.RuleId == "read-protocol-error");
        Assert.Equal("核对点位地址与数据类型配置", protocolFinding.Action);
    }

    [Fact]
    public void Persistence_failure_is_primary_when_only_storage_is_broken()
    {
        var evaluation = Engine.Evaluate(Snapshot() with
        {
            Persistence = Snapshot().Persistence with { MemoryHoldCount = 2 }
        });

        Assert.Equal(FaultStage.DataPersistence, evaluation.PrimaryStage);
    }

    [Fact]
    public void Business_verdict_failure_is_primary_when_everything_else_is_fine()
    {
        var evaluation = Engine.Evaluate(Snapshot() with
        {
            Judgement = Snapshot().Judgement with { EvaluationFailures = 3, OkCount = 10, NgCount = 2 }
        });

        Assert.Equal(FaultStage.BusinessJudgement, evaluation.PrimaryStage);
    }

    [Fact]
    public void No_traffic_means_unknown_not_abnormal()
    {
        // 没有通信样本 ≠ 通信异常：停机或刚启动时正是这样，不能报成故障。
        var evaluation = Engine.Evaluate(Snapshot() with
        {
            Plc = Snapshot().Plc with { HasTraffic = false, TotalRequests = 0 }
        });

        var check = Assert.Single(evaluation.Checks, item => item.Stage == FaultStage.PlcCommunication);
        Assert.Equal(FaultStageStatus.Unknown, check.Status);
        Assert.Null(evaluation.PrimaryStage);
    }

    [Fact]
    public void Latency_trend_only_fires_when_recent_window_is_really_slower()
    {
        var slow = Snapshot() with
        {
            Plc = Snapshot().Plc with
            {
                LatencyTrend = new PlcReadLatencyTrend
                {
                    WindowMinutes = 10,
                    RecentSampleCount = 60,
                    BaselineSampleCount = 60,
                    RecentP95Ms = 420,
                    BaselineP95Ms = 35
                }
            }
        };

        var fired = Engine.Evaluate(slow);
        Assert.Contains(fired.Findings, finding => finding.RuleId == "plc-read-latency-degraded");
        var finding = fired.Findings.First(item => item.RuleId == "plc-read-latency-degraded");
        Assert.Contains("35", finding.Detail);
        Assert.Contains("420", finding.Detail);

        // 只慢 10 毫秒不算"变慢" —— 差一点就报会把现场刷满噪音。
        var marginal = Snapshot() with
        {
            Plc = Snapshot().Plc with
            {
                LatencyTrend = new PlcReadLatencyTrend
                {
                    WindowMinutes = 10,
                    RecentSampleCount = 60,
                    BaselineSampleCount = 60,
                    RecentP95Ms = 45,
                    BaselineP95Ms = 35
                }
            }
        };

        Assert.DoesNotContain(
            Engine.Evaluate(marginal).Findings,
            finding => finding.RuleId == "plc-read-latency-degraded");
    }

    [Fact]
    public void Latency_trend_needs_a_baseline()
    {
        // 没有基线窗口就没有"变慢"可言。
        var noBaseline = Snapshot() with
        {
            Plc = Snapshot().Plc with
            {
                LatencyTrend = new PlcReadLatencyTrend
                {
                    WindowMinutes = 10,
                    RecentSampleCount = 60,
                    BaselineSampleCount = 0,
                    RecentP95Ms = 420
                }
            }
        };

        Assert.DoesNotContain(
            Engine.Evaluate(noBaseline).Findings,
            finding => finding.RuleId == "plc-read-latency-degraded");
    }

    [Fact]
    public void Failure_rate_rule_only_fires_above_threshold()
    {
        var low = Snapshot() with
        {
            Plc = Snapshot().Plc with { HasTraffic = true, TotalRequests = 100, FailureCount = 5 }
        };
        Assert.DoesNotContain(Engine.Evaluate(low).Findings, finding => finding.RuleId == "plc-failure-rate");

        var high = Snapshot() with
        {
            Plc = Snapshot().Plc with { HasTraffic = true, TotalRequests = 100, FailureCount = 30 }
        };
        Assert.Contains(Engine.Evaluate(high).Findings, finding => finding.RuleId == "plc-failure-rate");
    }

    [Fact]
    public void Sibling_rule_needs_at_least_two_slow_siblings()
    {
        // 一个工站慢可能是它自己的问题；两个以上同时慢才是链路问题。
        var one = Snapshot() with
        {
            Plc = Snapshot().Plc with { SiblingStationsDelayed = 1 }
        };
        Assert.DoesNotContain(Engine.Evaluate(one).Findings, finding => finding.RuleId == "plc-sibling-latency");

        var two = Snapshot() with
        {
            Plc = Snapshot().Plc with { SiblingStationsDelayed = 2 }
        };
        Assert.Contains(Engine.Evaluate(two).Findings, finding => finding.RuleId == "plc-sibling-latency");
    }

    [Fact]
    public void Every_finding_carries_a_stage_and_a_readable_detail()
    {
        var evaluation = Engine.Evaluate(Snapshot() with
        {
            Plc = Snapshot().Plc with { TimeoutCount = 3, DisconnectCount = 1 },
            Handshake = Snapshot().Handshake with { ConfirmPointFailures = 2 }
        });

        Assert.NotEmpty(evaluation.Findings);
        Assert.All(evaluation.Findings, finding =>
        {
            Assert.False(string.IsNullOrWhiteSpace(finding.Title));
            Assert.False(string.IsNullOrWhiteSpace(finding.Detail));
            Assert.InRange(finding.Confidence, 0, 1);
        });
    }

    [Fact]
    public void Checks_cover_every_stage_in_triage_order()
    {
        var evaluation = Engine.Evaluate(Snapshot());

        Assert.Equal(
            new[]
            {
                FaultStage.PlcCommunication,
                FaultStage.PlcHandshake,
                FaultStage.DataRead,
                FaultStage.DataPersistence,
                FaultStage.BusinessJudgement
            },
            evaluation.Checks.Select(check => check.Stage));
    }

    [Fact]
    public void Suggestion_service_orders_actions_by_triage_order()
    {
        var evaluation = Engine.Evaluate(Snapshot() with
        {
            Plc = Snapshot().Plc with { TimeoutCount = 3 },
            Read = Snapshot().Read with { ProtocolErrors = 1 }
        });
        var diagnosis = new FaultStationDiagnosis(
            "ST030", "采集工站", 3, 1, "一号 PLC", evaluation, FaultDiagnosisOptions.Default);
        var suggestions = new RuleBasedFaultSuggestionService();

        var actions = suggestions.SuggestActions(diagnosis);

        Assert.Equal(2, actions.Count);
        // 通信在读取之前 —— 先查通信，别一头扎进点位配置。
        Assert.Equal(FaultStage.PlcCommunication.Action(), actions[0]);
        // 读取这一段命中的是"地址/类型不合法"这条更具体的规则，
        // 它的动作比该段的通用动作更准，因此优先。
        Assert.Equal("核对点位地址与数据类型配置", actions[1]);
    }

    [Fact]
    public void Suggestion_service_falls_back_to_the_stage_action()
    {
        // 没有命中自带动作的规则时，用该段的通用动作。
        var evaluation = Engine.Evaluate(Snapshot() with
        {
            Plc = Snapshot().Plc with { TimeoutCount = 3 }
        });
        var diagnosis = new FaultStationDiagnosis(
            "ST030", "采集工站", 3, 1, "一号 PLC", evaluation, FaultDiagnosisOptions.Default);

        var actions = new RuleBasedFaultSuggestionService().SuggestActions(diagnosis);

        Assert.Equal([FaultStage.PlcCommunication.Action()], actions);
    }

    [Fact]
    public void Suggestion_service_composes_one_sentence_for_the_primary_direction()
    {
        var evaluation = Engine.Evaluate(Snapshot() with
        {
            Plc = Snapshot().Plc with { TimeoutCount = 3 }
        });
        var diagnosis = new FaultStationDiagnosis(
            "ST030", "采集工站", 3, 1, "一号 PLC", evaluation, FaultDiagnosisOptions.Default);

        var advice = new RuleBasedFaultSuggestionService().ComposeAdvice(diagnosis);

        Assert.StartsWith("建议", advice);
        Assert.Contains(FaultStage.PlcCommunication.Action(), advice);
    }

    [Fact]
    public void Plain_text_report_has_title_direction_evidence_and_advice()
    {
        var evaluation = Engine.Evaluate(Snapshot() with
        {
            Plc = Snapshot().Plc with { TimeoutCount = 16 }
        });
        var diagnosis = new FaultStationDiagnosis(
            "ST030", "采集工站", 3, 1, "一号 PLC", evaluation, FaultDiagnosisOptions.Default);
        var advice = new RuleBasedFaultSuggestionService().ComposeAdvice(diagnosis);

        var text = diagnosis.ToPlainText(advice);

        Assert.StartsWith("ST030 采集异常分析", text);
        Assert.Contains("优先排查方向为 PLC 通信。", text);
        Assert.Contains("- 出现 16 次读取超时。", text);
        Assert.Contains(advice, text);
    }

    /// <summary>一份"一切正常"的事实包；各用例只改自己关心的那几项。</summary>
    private static FaultEvidenceSnapshot Snapshot() => new()
    {
        CollectedAt = DateTime.Now,
        StationCode = "ST030",
        StationName = "采集工站",
        StationId = 3,
        PlcConnectionId = 1,
        PlcName = "一号 PLC",
        Plc = new PlcCommunicationEvidence
        {
            HasTraffic = true,
            TotalRequests = 100,
            FailureCount = 0,
            TimeoutCount = 0,
            LastSuccessAt = DateTime.Now.AddSeconds(-2),
            SiblingStationCount = 3,
            SiblingStationsDelayed = 0
        },
        Handshake = new HandshakeEvidence(),
        Read = new ReadEvidence(),
        Persistence = new PersistenceEvidence(),
        Judgement = new JudgementEvidence { OkCount = 20, NgCount = 1 },
        Alarms = new AlarmEvidence(),
        Mes = new MesEvidence()
    };
}
