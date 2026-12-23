namespace DataTrace.Application.Diagnostics;

/// <summary>
/// 诊断规则：判定一件事是否成立，并给出证据与建议。
/// </summary>
/// <remarks>
/// 规则是纯函数式的 —— 只看事实，不碰现场。这样每条规则都能单独测：
/// 喂一包事实，断言它命中或不命中、给出的证据句是否说清了数字。
/// </remarks>
public sealed record DiagnosticRule
{
    /// <summary>规则稳定标识（日志与测试用）。</summary>
    public required string Id { get; init; }

    /// <summary>命中后归到哪一段排查。</summary>
    public required FaultStage Stage { get; init; }

    /// <summary>命中时的短标题。</summary>
    public required string Title { get; init; }

    /// <summary>判定谓词：事实满足则命中。</summary>
    public required Func<FaultEvidenceSnapshot, FaultDiagnosisOptions, bool> IsMatch { get; init; }

    /// <summary>证据句生成：把事实里的数字写成人话。</summary>
    public required Func<FaultEvidenceSnapshot, FaultDiagnosisOptions, string> Describe { get; init; }

    /// <summary>置信度（0–1）。</summary>
    public double Confidence { get; init; } = 0.8;

    /// <summary>命中时的额外动作建议；为空则用该段默认动作。</summary>
    public string? Action { get; init; }
}

/// <summary>
/// 规则引擎：把一包事实变成逐段判定与命中清单。
/// </summary>
/// <remarks>
/// 判定顺序固定为 <see cref="FaultStage"/> 的枚举顺序，也就是决策树的次序。
/// 早段的异常是根因，晚段的异常多半是它的下游后果 —— 所以主方向取最早异常的那一段，
/// 其余段落的命中仍然列出，但排在后面（现场一眼能看出"这是连带现象"）。
/// </remarks>
public sealed class DiagnosticRuleEngine
{
    /// <summary>默认规则集。</summary>
    public static IReadOnlyList<DiagnosticRule> DefaultRules { get; } = BuildDefaultRules();

    private readonly IReadOnlyList<DiagnosticRule> _rules;

    public DiagnosticRuleEngine(IReadOnlyList<DiagnosticRule>? rules = null)
        => _rules = rules ?? DefaultRules;

    /// <summary>用一份事实做判定。</summary>
    public FaultEvaluation Evaluate(FaultEvidenceSnapshot snapshot, FaultDiagnosisOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        options ??= FaultDiagnosisOptions.Default;

        var findings = new List<FaultFinding>();
        foreach (var rule in _rules)
        {
            if (!rule.IsMatch(snapshot, options))
            {
                continue;
            }

            findings.Add(new FaultFinding(
                rule.Stage,
                rule.Id,
                rule.Title,
                rule.Describe(snapshot, options),
                rule.Confidence,
                rule.Action));
        }

        var checks = BuildChecks(snapshot, options, findings);
        return new FaultEvaluation(checks, findings);
    }

    /// <summary>逐段给出"正常/异常/无数据"，并附一句说明。</summary>
    private static IReadOnlyList<FaultStageCheck> BuildChecks(
        FaultEvidenceSnapshot snapshot,
        FaultDiagnosisOptions options,
        IReadOnlyList<FaultFinding> findings)
    {
        var checks = new List<FaultStageCheck>();
        foreach (var stage in Enum.GetValues<FaultStage>().OrderBy(stage => (int)stage))
        {
            var stageFindings = findings.Where(finding => finding.Stage == stage).ToList();
            if (stageFindings.Count > 0)
            {
                checks.Add(new FaultStageCheck(stage, FaultStageStatus.Abnormal, stageFindings[0].Detail));
                continue;
            }

            var (status, note) = DescribeHealthy(snapshot, options, stage);
            checks.Add(new FaultStageCheck(stage, status, note));
        }

        return checks;
    }

    /// <summary>这一段没有命中规则时的判定与说明。</summary>
    private static (FaultStageStatus Status, string Note) DescribeHealthy(
        FaultEvidenceSnapshot snapshot,
        FaultDiagnosisOptions options,
        FaultStage stage) => stage switch
        {
            FaultStage.PlcCommunication => DescribePlcCommunication(snapshot),
            FaultStage.PlcHandshake => DescribeHandshake(snapshot),
            FaultStage.DataRead => DescribeRead(snapshot),
            FaultStage.DataPersistence => DescribePersistence(snapshot),
            FaultStage.BusinessJudgement => DescribeJudgement(snapshot, options),
            _ => (FaultStageStatus.Unknown, "暂无判定口径")
        };

    private static (FaultStageStatus, string) DescribePlcCommunication(FaultEvidenceSnapshot snapshot)
    {
        var plc = snapshot.Plc;
        if (!plc.HasTraffic)
        {
            return (FaultStageStatus.Unknown, "没有通信样本，判不了。");
        }

        var since = plc.LastSuccessAt is { } at
            ? $"最近一次成功请求在 {(DateTime.Now - at).TotalSeconds:0} 秒前。"
            : "至今没有一次成功请求。";
        return (FaultStageStatus.Normal, $"通信正常：累计 {plc.TotalRequests} 次请求、失败 {plc.FailureCount} 次。{since}");
    }

    private static (FaultStageStatus, string) DescribeHandshake(FaultEvidenceSnapshot snapshot)
    {
        var handshake = snapshot.Handshake;
        var total = handshake.TriggerDetectionFailures
                    + handshake.EventIdentityFailures
                    + handshake.ConfirmPointFailures;
        return total == 0
            ? (FaultStageStatus.Normal, "握手各环节未见失败。")
            : (FaultStageStatus.Abnormal, "握手环节有失败。");
    }

    private static (FaultStageStatus, string) DescribeRead(FaultEvidenceSnapshot snapshot)
    {
        var read = snapshot.Read;
        var total = read.PlcReadFailures + read.FileSourceFailures + read.DecodeFailures;
        return total == 0
            ? (FaultStageStatus.Normal, "读取与解码未报失败。")
            : (FaultStageStatus.Abnormal, "读取环节有失败。");
    }

    private static (FaultStageStatus, string) DescribePersistence(FaultEvidenceSnapshot snapshot)
    {
        var persistence = snapshot.Persistence;
        if (persistence.MemoryHoldCount > 0)
        {
            return (FaultStageStatus.Abnormal, "有件只存在内存里。");
        }

        return (FaultStageStatus.Normal, persistence.DbWriteP95Ms is { } p95
            ? $"落库正常：写入 P95 {p95:0} ms。"
            : "落库未见失败。");
    }

    private static (FaultStageStatus, string) DescribeJudgement(
        FaultEvidenceSnapshot snapshot,
        FaultDiagnosisOptions options)
    {
        var judgement = snapshot.Judgement;
        var total = judgement.OkCount + judgement.NgCount;
        if (total == 0)
        {
            return (FaultStageStatus.Unknown, "窗口内没有判定结果，判不了。");
        }

        var ngShare = judgement.NgCount * 100.0 / total;
        return ngShare >= options.NgShareThresholdPercent
            ? (FaultStageStatus.Abnormal, $"不合格占比 {ngShare:0.#}%。")
            : (FaultStageStatus.Normal, $"判定正常：不合格占比 {ngShare:0.#}%。");
    }

    /// <summary>
    /// 默认规则集：五段各若干条，覆盖"通信/握手/读取/落库/判定"这条主线。
    /// </summary>
    /// <remarks>
    /// 阈值一律走 <see cref="FaultDiagnosisOptions"/>，不写死在代码里 ——
    /// 现场网络与节拍不同，同一条规则在不同现场该松该紧。
    /// </remarks>
    private static IReadOnlyList<DiagnosticRule> BuildDefaultRules() =>
    [
        new DiagnosticRule
        {
            Id = "plc-timeout",
            Stage = FaultStage.PlcCommunication,
            Title = "读取超时",
            IsMatch = (snapshot, _) => snapshot.Plc.TimeoutCount > 0,
            Describe = (snapshot, _) => $"出现 {snapshot.Plc.TimeoutCount} 次读取超时。",
            Confidence = 0.9
        },
        new DiagnosticRule
        {
            Id = "plc-disconnect",
            Stage = FaultStage.PlcCommunication,
            Title = "PLC 连接中断",
            IsMatch = (snapshot, _) => snapshot.Plc.DisconnectCount > 0,
            Describe = (snapshot, _) =>
                $"PLC 连接中断 {snapshot.Plc.DisconnectCount} 次，重连 {snapshot.Plc.ReconnectCount} 次。",
            Confidence = 0.9
        },
        new DiagnosticRule
        {
            Id = "plc-failure-rate",
            Stage = FaultStage.PlcCommunication,
            Title = "通信失败率偏高",
            IsMatch = (snapshot, options) =>
                snapshot.Plc.HasTraffic
                && snapshot.Plc.TotalRequests > 0
                && (double)snapshot.Plc.FailureCount / snapshot.Plc.TotalRequests >= options.PlcFailureRateThreshold,
            Describe = (snapshot, options) =>
                $"通信失败率 {(double)snapshot.Plc.FailureCount / Math.Max(1, snapshot.Plc.TotalRequests) * 100:0.#}%"
                + $"（失败 {snapshot.Plc.FailureCount} / 共 {snapshot.Plc.TotalRequests} 次请求）。",
            Confidence = 0.75
        },
        new DiagnosticRule
        {
            Id = "plc-read-latency-degraded",
            Stage = FaultStage.PlcCommunication,
            Title = "读取耗时上升",
            IsMatch = (snapshot, options) =>
                snapshot.Plc.LatencyTrend is { } trend
                && trend.IsRecentlySlower(options.LatencyDegradationRatio)
                && trend.RecentP95Ms - trend.BaselineP95Ms >= options.LatencyDegradationMinDeltaMs,
            Describe = (snapshot, _) =>
            {
                var trend = snapshot.Plc.LatencyTrend!;
                return $"最近 {trend.WindowMinutes} 分钟读取 P95 耗时由 {trend.BaselineP95Ms:0} ms 增加至 {trend.RecentP95Ms:0} ms。";
            },
            Confidence = 0.85
        },
        new DiagnosticRule
        {
            Id = "plc-sibling-latency",
            Stage = FaultStage.PlcCommunication,
            Title = "同 PLC 多工站同时变慢",
            IsMatch = (snapshot, _) => snapshot.Plc.SiblingStationsDelayed >= 2,
            Describe = (snapshot, _) =>
                $"同一 PLC 下另外 {snapshot.Plc.SiblingStationsDelayed} 个工站同时出现延迟。",
            Confidence = 0.7
        },
        new DiagnosticRule
        {
            Id = "plc-scan-missed",
            Stage = FaultStage.PlcCommunication,
            Title = "扫描漏采",
            IsMatch = (snapshot, _) => snapshot.Plc.MissedScanCount > 0,
            Describe = (snapshot, _) => $"该 PLC 扫描漏采 {snapshot.Plc.MissedScanCount} 次。",
            Confidence = 0.7
        },

        new DiagnosticRule
        {
            Id = "handshake-trigger",
            Stage = FaultStage.PlcHandshake,
            Title = "触发检测失败",
            IsMatch = (snapshot, _) => snapshot.Handshake.TriggerDetectionFailures > 0,
            Describe = (snapshot, _) =>
                $"触发检测阶段失败 {snapshot.Handshake.TriggerDetectionFailures} 次。",
            Confidence = 0.9
        },
        new DiagnosticRule
        {
            Id = "handshake-identity",
            Stage = FaultStage.PlcHandshake,
            Title = "事件身份锁定失败",
            IsMatch = (snapshot, _) => snapshot.Handshake.EventIdentityFailures > 0,
            Describe = (snapshot, _) =>
                $"事件身份锁定失败 {snapshot.Handshake.EventIdentityFailures} 次。",
            Confidence = 0.85
        },
        new DiagnosticRule
        {
            Id = "handshake-confirm-point",
            Stage = FaultStage.PlcHandshake,
            Title = "确认点位失败",
            IsMatch = (snapshot, _) => snapshot.Handshake.ConfirmPointFailures > 0,
            Describe = (snapshot, _) =>
                $"确认状态点位读写失败 {snapshot.Handshake.ConfirmPointFailures} 次。",
            Confidence = 0.85
        },
        new DiagnosticRule
        {
            Id = "handshake-timeout",
            Stage = FaultStage.PlcHandshake,
            Title = "握手超时",
            IsMatch = (snapshot, _) => snapshot.Handshake.HandshakeTimeouts > 0,
            Describe = (snapshot, _) => $"握手环节超时 {snapshot.Handshake.HandshakeTimeouts} 次。",
            Confidence = 0.8
        },

        new DiagnosticRule
        {
            Id = "read-plc-failed",
            Stage = FaultStage.DataRead,
            Title = "PLC 读取失败",
            IsMatch = (snapshot, _) => snapshot.Read.PlcReadFailures > 0,
            Describe = (snapshot, _) => $"PLC 读取失败 {snapshot.Read.PlcReadFailures} 次。",
            Confidence = 0.85
        },
        new DiagnosticRule
        {
            Id = "read-protocol-error",
            Stage = FaultStage.DataRead,
            Title = "地址或数据类型不合法",
            IsMatch = (snapshot, _) => snapshot.Read.ProtocolErrors > 0,
            Describe = (snapshot, _) =>
                $"有 {snapshot.Read.ProtocolErrors} 次读取因地址或数据类型不合法失败。",
            Confidence = 0.9,
            Action = "核对点位地址与数据类型配置"
        },
        new DiagnosticRule
        {
            Id = "read-file-source-failed",
            Stage = FaultStage.DataRead,
            Title = "文件源读取失败",
            IsMatch = (snapshot, _) => snapshot.Read.FileSourceFailures > 0,
            Describe = (snapshot, _) => $"文件源读取失败 {snapshot.Read.FileSourceFailures} 次。",
            Confidence = 0.85,
            Action = "核对设备文件产出与字段路径"
        },
        new DiagnosticRule
        {
            Id = "read-decode-failed",
            Stage = FaultStage.DataRead,
            Title = "字段解码失败",
            IsMatch = (snapshot, _) => snapshot.Read.DecodeFailures > 0,
            Describe = (snapshot, _) => $"字段解码失败 {snapshot.Read.DecodeFailures} 次。",
            Confidence = 0.8,
            Action = "核对数据类型、倍率与字序"
        },

        new DiagnosticRule
        {
            Id = "persistence-memory-hold",
            Stage = FaultStage.DataPersistence,
            Title = "双存储失效",
            IsMatch = (snapshot, _) => snapshot.Persistence.MemoryHoldCount > 0,
            Describe = (snapshot, _) =>
                $"有 {snapshot.Persistence.MemoryHoldCount} 件只存在内存里（月库与本地缓存均失败）。",
            Confidence = 0.95,
            Action = "立即检查数据盘与月库文件，再看补传队列"
        },
        new DiagnosticRule
        {
            Id = "persistence-db-write-failed",
            Stage = FaultStage.DataPersistence,
            Title = "写入运行库失败",
            IsMatch = (snapshot, _) => snapshot.Persistence.RuntimeDbWriteFailures > 0,
            Describe = (snapshot, _) =>
                $"写入运行库失败 {snapshot.Persistence.RuntimeDbWriteFailures} 次，转存本地缓存 {snapshot.Persistence.SpooledCount} 件。",
            Confidence = 0.85
        },
        new DiagnosticRule
        {
            Id = "persistence-session-index-failed",
            Stage = FaultStage.DataPersistence,
            Title = "会话索引写入失败",
            IsMatch = (snapshot, _) => snapshot.Persistence.SessionIndexFailures > 0,
            Describe = (snapshot, _) =>
                $"会话索引写入失败 {snapshot.Persistence.SessionIndexFailures} 次。",
            Confidence = 0.75
        },
        new DiagnosticRule
        {
            Id = "persistence-db-write-slow",
            Stage = FaultStage.DataPersistence,
            Title = "写库变慢",
            IsMatch = (snapshot, options) =>
                snapshot.Persistence.DbWriteP95Ms is { } p95 && p95 >= options.DbWriteP95ThresholdMs,
            Describe = (snapshot, _) =>
                $"数据库写入 P95 耗时 {snapshot.Persistence.DbWriteP95Ms:0} ms。",
            Confidence = 0.7
        },
        new DiagnosticRule
        {
            Id = "persistence-backlog",
            Stage = FaultStage.DataPersistence,
            Title = "补传积压",
            IsMatch = (snapshot, _) => snapshot.Persistence.SpoolBacklog > 0,
            Describe = (snapshot, _) =>
                $"补传队列积压 {snapshot.Persistence.SpoolBacklog} 件，其中 {snapshot.Persistence.ManualReviewCount} 件需人工核对。",
            Confidence = 0.7
        },

        new DiagnosticRule
        {
            Id = "judgement-evaluation-failed",
            Stage = FaultStage.BusinessJudgement,
            Title = "质量判定失败",
            IsMatch = (snapshot, _) => snapshot.Judgement.EvaluationFailures > 0,
            Describe = (snapshot, _) =>
                $"质量判定阶段失败 {snapshot.Judgement.EvaluationFailures} 次。",
            Confidence = 0.8,
            Action = "核对限值、型号与判定模式配置"
        },
        new DiagnosticRule
        {
            Id = "judgement-curve-failed",
            Stage = FaultStage.BusinessJudgement,
            Title = "曲线处理失败",
            IsMatch = (snapshot, _) => snapshot.Judgement.CurveProcessingFailures > 0,
            Describe = (snapshot, _) =>
                $"曲线处理失败 {snapshot.Judgement.CurveProcessingFailures} 次。",
            Confidence = 0.75
        },
        new DiagnosticRule
        {
            Id = "judgement-writeback-unconfirmed",
            Stage = FaultStage.BusinessJudgement,
            Title = "响应码回写未确认",
            IsMatch = (snapshot, _) => snapshot.Judgement.UnconfirmedWriteBacks > 0,
            Describe = (snapshot, _) =>
                $"有 {snapshot.Judgement.UnconfirmedWriteBacks} 件已落库但 PLC 尚未确认响应码。",
            Confidence = 0.8,
            Action = "检查响应码地址与设备侧确认逻辑"
        },
        new DiagnosticRule
        {
            Id = "judgement-ng-share",
            Stage = FaultStage.BusinessJudgement,
            Title = "不合格占比偏高",
            IsMatch = (snapshot, options) =>
            {
                var judgement = snapshot.Judgement;
                var total = judgement.OkCount + judgement.NgCount;
                return total > 0 && judgement.NgCount * 100.0 / total >= options.NgShareThresholdPercent;
            },
            Describe = (snapshot, _) =>
            {
                var judgement = snapshot.Judgement;
                var total = judgement.OkCount + judgement.NgCount;
                return $"窗口内不合格 {judgement.NgCount} / {total} 件（{(double)judgement.NgCount / total * 100:0.#}%）。";
            },
            Confidence = 0.6,
            Action = "先看这一件是不合格还是没采成，再谈限值"
        }
    ];
}
