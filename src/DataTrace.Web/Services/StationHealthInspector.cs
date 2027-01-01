using System.Text.RegularExpressions;
using DataTrace.Application.Configuration;
using DataTrace.Application.Realtime;
using DataTrace.Collector;
using DataTrace.Domain.Acquisition;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Globalization;
using DataTrace.Plc.Addresses;

namespace DataTrace.Web.Services;

/// <summary>
/// 工站配置实时健康检查：把发布前检查与影响分析里的常用检查前移到编辑过程。
/// 只做内存计算，随页面每次渲染与 PLC 运行状态变化实时刷新；结果按
/// 必须修复 / 建议优化 / 尚未验证 / 已验证通过四类呈现，不输出单一健康评分。
/// </summary>
public static class StationHealthInspector
{
    private static readonly string[] AllKeys =
    [
        StationHealthCheckKeys.PlcCommunication,
        StationHealthCheckKeys.TriggerAddress,
        StationHealthCheckKeys.Points,
        StationHealthCheckKeys.AddressConflict,
        StationHealthCheckKeys.Recipes,
        StationHealthCheckKeys.Curves,
        StationHealthCheckKeys.DataStorage,
        StationHealthCheckKeys.Mes,
        StationHealthCheckKeys.Basic,
        StationHealthCheckKeys.Alarms
    ];

    public static StationHealthReport Inspect(
        Station station,
        IReadOnlyList<Station> allStations,
        IReadOnlyList<PlcConnection> plcs,
        IReadOnlyList<Recipe> recipes,
        SystemSettings? settings = null,
        IReadOnlyList<PlcAddressOccupancy>? reservedOccupancies = null,
        IReadOnlyList<PlcRuntimeStatus>? plcStatuses = null,
        StationTrialResult? trial = null,
        string? occupiedAddressOverride = null,
        int? ignoreStationId = null)
    {
        ArgumentNullException.ThrowIfNull(station);
        allStations ??= [];
        plcs ??= [];
        recipes ??= [];
        settings ??= new SystemSettings();
        reservedOccupancies ??= [];
        plcStatuses ??= [];

        var target = CloneWithOccupiedAddress(station, occupiedAddressOverride);
        var ignoredId = ignoreStationId ?? (target.Id > 0 ? target.Id : null);
        var buckets = AllKeys.ToDictionary(key => key, _ => new List<StationHealthFinding>(), StringComparer.Ordinal);
        var plc = plcs.FirstOrDefault(item => item.Id == target.PlcConnectionId);

        // 1. 复用发布前检查：错误进入「必须修复」，警告进入「建议优化」；地址冲突改为下方结构化分析。
        var baseline = StationConfigInspector.Inspect(
            target,
            allStations,
            plcs,
            recipes,
            occupiedAddressOverride: null,
            ignoreStationId: ignoredId);
        foreach (var issue in baseline.Issues)
        {
            if (string.Equals(issue.Category, "地址冲突", StringComparison.Ordinal)
                || string.Equals(issue.Category, "PLC 依赖", StringComparison.Ordinal)
                || string.Equals(issue.Severity, StationIssueSeverity.Info, StringComparison.Ordinal))
            {
                continue;
            }

            var key = ClassifyIssue(issue);
            var grade = issue.IsError ? StationHealthGrade.MustFix : StationHealthGrade.Suggestion;
            var finding = new StationHealthFinding(
                key,
                grade,
                IssueTitle(issue),
                issue.Message,
                SuggestForIssue(issue, key),
                ActionsForIssue(issue, key, target, recipes),
                ExtractTagName(issue.Message, target),
                ExtractCurveCode(issue.Message, target));
            AddFinding(buckets[key], finding);
        }

        // 2. 结构化地址冲突：给出占用类型/范围、重叠范围、可替换空闲范围与定位动作。
        var ownUsages = plc is null
            ? []
            : PlcAddressConflictAnalyzer.CollectUsages(plc.Brand, null, null, target, [], null);
        var peerUsages = plc is null
            ? []
            : allStations
                .Where(item => item is not null && item.PlcConnectionId == plc.Id
                               && (ignoredId is null || item.Id != ignoredId))
                .SelectMany(peer => PlcAddressConflictAnalyzer.CollectUsages(
                    plc.Brand, null, null, currentStation: null, peerStations: [peer], connection: null))
                .ToList();
        var heartbeatUsages = plc is null
            ? []
            : PlcAddressConflictAnalyzer.CollectUsages(plc.Brand, null, [], null, [], plc);
        var conflictTagNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (plc is not null)
        {
            var conflictFindings = BuildConflictFindings(
                plc, target, allStations, ownUsages, peerUsages, heartbeatUsages, reservedOccupancies, conflictTagNames);
            foreach (var finding in conflictFindings)
            {
                AddFinding(buckets[StationHealthCheckKeys.AddressConflict], finding);
            }
        }
        else
        {
            AddFinding(buckets[StationHealthCheckKeys.AddressConflict], new StationHealthFinding(
                StationHealthCheckKeys.AddressConflict,
                StationHealthGrade.Unverified,
                "尚未选择所属 PLC，无法检查地址冲突",
                "工站没有关联到有效的 PLC 连接，无法按 PLC 品牌解析地址并比对占用。",
                "先在基本参数中选择所属 PLC；若还没有 PLC，请先到「PLC 连接」页添加。",
                [
                    new StationHealthAction("定位 PLC 选择", StationHealthActionKinds.LocateField, "plc", 0),
                    new StationHealthAction("查看 PLC 连接", StationHealthActionKinds.OpenUrl, "/config/plc")
                ]));
        }

        // 3. PLC 通信：读取运行状态；未观测到结果时如实归入「尚未验证」。
        BuildPlcCommunicationCheck(target, plc, plcStatuses, buckets[StationHealthCheckKeys.PlcCommunication]);

        // 4. 触发地址：策略不需要 PLC 触发时可留空；填写了仍需按品牌校验。
        var needsPlcTrigger = AcquisitionStrategyConfig.RequiresPlcTrigger(target);
        if (plc is { } triggerPlc && !needsPlcTrigger && !string.IsNullOrWhiteSpace(target.TriggerAddress)
            && !PlcAddressValidator.TryValidate(triggerPlc.Brand, target.TriggerAddress, out _, out var optionalTriggerError))
        {
            AddFinding(buckets[StationHealthCheckKeys.TriggerAddress], new StationHealthFinding(
                StationHealthCheckKeys.TriggerAddress,
                StationHealthGrade.MustFix,
                "触发地址非法",
                $"触发 / 回写地址「{target.TriggerAddress.Trim()}」无法按 {triggerPlc.Brand} 规则解析：{optionalTriggerError ?? "地址不合法"}",
                "按提示修正触发地址为当前 PLC 品牌支持的字地址，或清空不需要的触发地址。",
                [new StationHealthAction("定位触发地址", StationHealthActionKinds.LocateField, "trigger", 0)]));
        }

        if (plc is null && buckets[StationHealthCheckKeys.TriggerAddress].Count == 0)
        {
            AddFinding(buckets[StationHealthCheckKeys.TriggerAddress], new StationHealthFinding(
                StationHealthCheckKeys.TriggerAddress,
                StationHealthGrade.Unverified,
                "触发地址尚未验证",
                "未关联有效 PLC 连接，无法按品牌校验触发 / 回写地址。",
                "先选择所属 PLC 后再检查触发地址；需要 PLC 触发时请填写字地址并确认触发值。",
                [new StationHealthAction("定位 PLC 选择", StationHealthActionKinds.LocateField, "plc", 0)]));
        }

        // 5. 点位配置：结构校验 + 质量点位单位 + 未试读点位（冲突/已报错点位不再重复记为待检查）。
        BuildPointFindings(target, recipes, trial, buckets[StationHealthCheckKeys.Points], conflictTagNames);

        // 6. 型号配置：配方覆盖错误来自发布前检查，另补充未配置/未选生效型号的优化建议。
        BuildRecipeFindings(target, recipes, settings, buckets[StationHealthCheckKeys.Recipes]);

        // 7. 曲线配置：结构校验 + 未配置波形判据建议 + 试读读齐检查。
        BuildCurveFindings(target, trial, buckets[StationHealthCheckKeys.Curves]);

        // 8. 数据存储：文件源路径、格式与样本/试读验证。
        BuildDataStorageFindings(target, trial, buckets[StationHealthCheckKeys.DataStorage]);

        // 9. MES 配置：未启用以「未启用」展示；启用后检查端点与末站映射。
        BuildMesFindings(target, allStations, settings, buckets[StationHealthCheckKeys.Mes]);

        // 10. 设备状态与直连 PLC 报警：试读校验、未定义状态码与多离散位合并优化建议。
        BuildDeviceStateFindings(target, plc, trial, buckets[StationHealthCheckKeys.Basic]);
        BuildAlarmFindings(target, plc, trial, buckets[StationHealthCheckKeys.Alarms]);

        var checks = new List<StationHealthCheck>
        {
            BuildCheck(StationHealthCheckKeys.PlcCommunication, "PLC 通信", buckets[StationHealthCheckKeys.PlcCommunication],
                notEnabled: plc is { Enabled: false } && buckets[StationHealthCheckKeys.PlcCommunication].Count == 0,
                passedSummary: plc is null ? "" : $"PLC「{plc.Name}」通信正常",
                notEnabledSummary: plc is null ? "尚未选择 PLC" : $"所属 PLC「{plc.Name}」已停用，未进行通信检查"),
            BuildCheck(StationHealthCheckKeys.TriggerAddress, "触发地址", buckets[StationHealthCheckKeys.TriggerAddress],
                passedSummary: needsPlcTrigger ? "触发地址、触发值与握手协议检查通过" : "当前采集策略无需 PLC 触发地址"),
            BuildCheck(StationHealthCheckKeys.Points, "点位配置", buckets[StationHealthCheckKeys.Points],
                passedSummary: target.Tags.Any(tag => tag.Enabled && tag.Source == TagDataSource.Plc)
                    ? "点位配置与试读验证通过"
                    : "点位配置检查通过"),
            BuildCheck(StationHealthCheckKeys.AddressConflict, "地址冲突", buckets[StationHealthCheckKeys.AddressConflict],
                passedSummary: "未发现点位、曲线、握手/固定地址、心跳之间的地址重叠"),
            BuildCheck(StationHealthCheckKeys.Recipes, "型号配置", buckets[StationHealthCheckKeys.Recipes],
                passedSummary: "型号配方限值与覆盖检查通过"),
            BuildCheck(StationHealthCheckKeys.Curves, "曲线配置", buckets[StationHealthCheckKeys.Curves],
                passedSummary: target.Curves.Count == 0 ? "未配置曲线（可选）" : "曲线配置检查通过"),
            BuildCheck(StationHealthCheckKeys.DataStorage, "数据存储", buckets[StationHealthCheckKeys.DataStorage],
                passedSummary: "仅 PLC 采集，无外部数据文件依赖"),
            BuildCheck(StationHealthCheckKeys.Mes, "MES 配置", buckets[StationHealthCheckKeys.Mes],
                notEnabled: !settings.MesEnabled,
                notEnabledSummary: "未启用 MES 出站（在系统设置中开启后可检查 MES 映射）"),
            BuildCheck(StationHealthCheckKeys.Basic, "基本配置", buckets[StationHealthCheckKeys.Basic],
                passedSummary: "工站编码、名称、顺序、线体角色与采集策略检查通过"),
            BuildCheck(StationHealthCheckKeys.Alarms, "报警配置", buckets[StationHealthCheckKeys.Alarms],
                passedSummary: target.Alarms.Count == 0
                    ? "未配置自定义报警（可选）"
                    : $"已配置 {target.Alarms.Count} 条自定义报警，检查通过")
        };

        var findings = checks.SelectMany(check => check.Findings)
            .OrderBy(finding => (int)finding.Grade)
            .ThenBy(finding => CheckOrder(finding.CheckKey))
            .ThenBy(finding => finding.Title, StringComparer.Ordinal)
            .ToList();
        return new StationHealthReport(
            string.IsNullOrWhiteSpace(target.Code) ? "(未命名)" : target.Code.Trim(),
            checks,
            findings);
    }

    public static StationHealthReport Inspect(AppConfigurationSnapshot snapshot, Station station, int? ignoreStationId = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(station);
        return Inspect(
            station,
            snapshot.Stations,
            snapshot.PlcConnections,
            snapshot.Recipes,
            snapshot.Settings,
            ignoreStationId: ignoreStationId);
    }

    private static void BuildPlcCommunicationCheck(
        Station target,
        PlcConnection? plc,
        IReadOnlyList<PlcRuntimeStatus> plcStatuses,
        List<StationHealthFinding> findings)
    {
        if (plc is null)
        {
            AddFinding(findings, new StationHealthFinding(
                StationHealthCheckKeys.PlcCommunication,
                StationHealthGrade.MustFix,
                "未选择有效的所属 PLC",
                "工站没有关联到有效的 PLC 连接，无法判断通信状态。",
                "在基本参数中选择所属 PLC；若列表为空，请先到「PLC 连接」页创建连接。",
                [
                    new StationHealthAction("定位 PLC 选择", StationHealthActionKinds.LocateField, "plc", 0),
                    new StationHealthAction("查看 PLC 连接", StationHealthActionKinds.OpenUrl, "/config/plc")
                ]));
            return;
        }

        if (!plc.Enabled)
        {
            return;
        }

        var status = plcStatuses.FirstOrDefault(item => item.PlcConnectionId == plc.Id);
        if (status is null)
        {
            AddFinding(findings, new StationHealthFinding(
                StationHealthCheckKeys.PlcCommunication,
                StationHealthGrade.Unverified,
                "PLC 通信尚未验证",
                $"尚未观测到 PLC「{plc.Name}」（{plc.Host}:{plc.Port}）的通信结果；软件不会在未通信时假定连接正常。",
                "点击「试读一次」验证连接，或等待采集服务建立连接后复查；也可到 PLC 连接页做读取测试。",
                [
                    new StationHealthAction("试读验证", StationHealthActionKinds.TrialRead, "trial", 1),
                    new StationHealthAction("查看 PLC 配置", StationHealthActionKinds.OpenUrl, "/config/plc")
                ]));
            return;
        }

        if (status.Connected || status.State == PlcConnectionState.Connected)
        {
            return;
        }

        if (status.State == PlcConnectionState.Disconnected)
        {
            AddFinding(findings, new StationHealthFinding(
                StationHealthCheckKeys.PlcCommunication,
                StationHealthGrade.MustFix,
                "PLC 通信异常",
                $"PLC「{plc.Name}」（{plc.Host}:{plc.Port}）当前已断开：{status.LastError ?? "未返回具体错误"}",
                "检查 PLC 电源、网络、IP/端口与站号配置，确认后点击「试读一次」重试。",
                [
                    new StationHealthAction("试读验证", StationHealthActionKinds.TrialRead, "trial", 1),
                    new StationHealthAction("查看 PLC 配置", StationHealthActionKinds.OpenUrl, "/config/plc"),
                    new StationHealthAction("定位 PLC 选择", StationHealthActionKinds.LocateField, "plc", 0)
                ]));
            return;
        }

        var stateText = status.State switch
        {
            PlcConnectionState.Connecting => "正在连接",
            _ => "尚未连接"
        };
        AddFinding(findings, new StationHealthFinding(
            StationHealthCheckKeys.PlcCommunication,
            StationHealthGrade.Unverified,
            "PLC 通信尚未完成验证",
            $"PLC「{plc.Name}」当前状态：{stateText}，尚未确认可以稳定读写。",
            "等待采集服务连接完成，或点击「试读一次」验证当前连接配置。",
            [
                new StationHealthAction("试读验证", StationHealthActionKinds.TrialRead, "trial", 1),
                new StationHealthAction("查看 PLC 配置", StationHealthActionKinds.OpenUrl, "/config/plc")
            ]));
    }

    private static void BuildPointFindings(
        Station target,
        IReadOnlyList<Recipe> recipes,
        StationTrialResult? trial,
        List<StationHealthFinding> findings,
        IReadOnlySet<string> conflictTagNames)
    {
        var blockedNames = new HashSet<string>(conflictTagNames, StringComparer.OrdinalIgnoreCase);
        foreach (var finding in findings.Where(item => item.Grade == StationHealthGrade.MustFix))
        {
            if (!string.IsNullOrWhiteSpace(finding.TagName))
            {
                blockedNames.Add(finding.TagName);
            }
        }

        foreach (var tag in target.Tags.Where(tag => tag is not null))
        {
            if (tag.Enabled && tag.Purpose == TagPurpose.QualityMeasurement && string.IsNullOrWhiteSpace(tag.Unit))
            {
                AddFinding(findings, new StationHealthFinding(
                    StationHealthCheckKeys.Points,
                    StationHealthGrade.MustFix,
                    $"质量点位「{tag.Name}」缺少单位",
                    $"点位「{tag.Name}」用于连续质量测量/SPC，但未填写工程单位。",
                    "编辑该点位并填写工程单位（如 kN、mm），否则规格限值、SPC 与报表无法带单位判定。",
                    [new StationHealthAction("定位点位", StationHealthActionKinds.EditTag, tag.Name, 1, tag.Id > 0 ? tag.Id : null)],
                    tag.Name));
                blockedNames.Add(tag.Name);
            }

            if (tag.Enabled && tag.Purpose == TagPurpose.QualityMeasurement
                && tag.LowerLimit is null && tag.UpperLimit is null
                && !blockedNames.Contains(tag.Name))
            {
                AddFinding(findings, new StationHealthFinding(
                    StationHealthCheckKeys.Points,
                    StationHealthGrade.Suggestion,
                    $"质量点位「{tag.Name}」未设置规格限值",
                    $"点位「{tag.Name}」为连续质量测量点位，但未配置规格上下限，只记录数值、不参与合格判定。",
                    "如该点位需要参与合格判定，请编辑点位补充规格下限/上限或预警限值。",
                    [new StationHealthAction("定位点位", StationHealthActionKinds.EditTag, tag.Name, 1, tag.Id > 0 ? tag.Id : null)],
                    tag.Name));
            }
        }

        var plcTags = target.Tags.Where(tag => tag is not null && tag.Enabled && tag.Source == TagDataSource.Plc).ToList();
        if (trial is null)
        {
            foreach (var tag in plcTags.Where(tag => !blockedNames.Contains(tag.Name)))
            {
                AddFinding(findings, new StationHealthFinding(
                    StationHealthCheckKeys.Points,
                    StationHealthGrade.Unverified,
                    $"点位「{tag.Name}」待试读验证",
                    $"点位「{tag.Name}」（{FormatTagTypeLabel(tag)}，地址 {tag.Address}）尚未通过试读验证读取值、字序与地址配对。",
                    "点击「试读一次」验证该点位；通过后该项自动转为已验证，若读取失败请检查地址、数据类型长度与 PLC 通信。",
                    [
                        new StationHealthAction("试读验证", StationHealthActionKinds.TrialRead, "trial", 1),
                        new StationHealthAction("定位点位", StationHealthActionKinds.EditTag, tag.Name, 1, tag.Id > 0 ? tag.Id : null)
                    ],
                    tag.Name));
            }

            return;
        }

        if (!trial.Ok)
        {
            var pending = plcTags.Count(tag => !blockedNames.Contains(tag.Name));
            AddFinding(findings, new StationHealthFinding(
                StationHealthCheckKeys.Points,
                StationHealthGrade.Unverified,
                $"试读未完成，{pending} 个启用点位待检查",
                $"最近一次试读未成功：{trial.Error}",
                "先解决 PLC 通信或试读阻塞原因，再点击「试读一次」验证全部启用点位。",
                [new StationHealthAction("试读验证", StationHealthActionKinds.TrialRead, "trial", 1)]));
            return;
        }

        foreach (var tag in plcTags)
        {
            var read = FindTrialTag(trial, tag);
            if (read is null)
            {
                if (!blockedNames.Contains(tag.Name))
                {
                    AddFinding(findings, new StationHealthFinding(
                        StationHealthCheckKeys.Points,
                        StationHealthGrade.Unverified,
                        $"点位「{tag.Name}」待试读验证",
                        $"最近一次试读没有返回点位「{tag.Name}」的结果，无法确认地址 {tag.Address} 的读取配对。",
                        "确认点位已启用后重新点击「试读一次」。",
                        [
                            new StationHealthAction("试读验证", StationHealthActionKinds.TrialRead, "trial", 1),
                            new StationHealthAction("定位点位", StationHealthActionKinds.EditTag, tag.Name, 1, tag.Id > 0 ? tag.Id : null)
                        ],
                        tag.Name));
                }

                continue;
            }

            if (read.ReadFailed)
            {
                AddFinding(findings, new StationHealthFinding(
                    StationHealthCheckKeys.Points,
                    StationHealthGrade.MustFix,
                    $"点位「{tag.Name}」试读未读到数据",
                    $"点位「{tag.Name}」（{FormatTagTypeLabel(tag)}，地址 {tag.Address}）在最近一次试读中读取失败。",
                    "检查地址是否存在越界/位地址、数据类型与字符串长度是否匹配，并确认 PLC 通信正常后重新试读。",
                    [
                        new StationHealthAction("定位点位", StationHealthActionKinds.EditTag, tag.Name, 1, tag.Id > 0 ? tag.Id : null),
                        new StationHealthAction("重新试读", StationHealthActionKinds.TrialRead, "trial", 1)
                    ],
                    tag.Name));
            }
        }
    }

    private static void BuildRecipeFindings(
        Station target,
        IReadOnlyList<Recipe> recipes,
        SystemSettings settings,
        List<StationHealthFinding> findings)
    {
        if (recipes.Count == 0)
        {
            AddFinding(findings, new StationHealthFinding(
                StationHealthCheckKeys.Recipes,
                StationHealthGrade.Suggestion,
                "尚未配置型号配方",
                "系统里还没有型号配方，所有点位只能按默认限值判定，无法按生产型号切换规格。",
                "如需多型号生产，请到型号配方页创建并启用配方；当前不影响单型号使用默认限值。",
                [new StationHealthAction("查看型号配方", StationHealthActionKinds.OpenUrl, "/config/recipes")]));
            return;
        }

        var active = recipes.FirstOrDefault(recipe => recipe.Id == settings.ActiveRecipeId);
        if (active is null || !active.Enabled)
        {
            AddFinding(findings, new StationHealthFinding(
                StationHealthCheckKeys.Recipes,
                StationHealthGrade.Suggestion,
                "尚未选择当前生效型号",
                active is null
                    ? "当前未选择生效型号，采集与判定将按点位默认限值执行。"
                    : $"型号「{active.Code} {active.Name}」已停用，当前没有生效型号，按点位默认限值执行。",
                "到型号配方页启用并选择当前生产型号，再核对本工站点位的型号限值覆盖。",
                [new StationHealthAction("查看型号配方", StationHealthActionKinds.OpenUrl, "/config/recipes")]));
        }
    }

    private static void BuildCurveFindings(
        Station target,
        StationTrialResult? trial,
        List<StationHealthFinding> findings)
    {
        if (trial is { Ok: true })
        {
            foreach (var curve in target.Curves.Where(curve => curve.Enabled))
            {
                var read = trial.Curves.FirstOrDefault(item =>
                    string.Equals(item.Name, curve.Name, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(item.Name, curve.Code, StringComparison.OrdinalIgnoreCase));
                if (read is not null && !read.ReadOk)
                {
                    AddFinding(findings, new StationHealthFinding(
                        StationHealthCheckKeys.Curves,
                        StationHealthGrade.MustFix,
                        $"曲线「{curve.Code}」试读未读齐",
                        $"曲线「{curve.Code} {curve.Name}」在最近一次试读中未读齐：{read.Detail}（起始地址 {read.Address}）。",
                        "检查曲线点数、序列起始地址、数据类型与步长是否与实际 PLC 数据区匹配，修正后重新试读。",
                        [
                            new StationHealthAction("定位曲线", StationHealthActionKinds.EditCurve, curve.Code, 2, curve.Id > 0 ? curve.Id : null),
                            new StationHealthAction("重新试读", StationHealthActionKinds.TrialRead, "trial", 2)
                        ],
                        CurveCode: curve.Code));
                }
            }
        }

        foreach (var curve in target.Curves.Where(curve => curve.Enabled))
        {
            if (!curve.Criteria.Any(criteria => criteria.Enabled))
            {
                AddFinding(findings, new StationHealthFinding(
                    StationHealthCheckKeys.Curves,
                    StationHealthGrade.Suggestion,
                    $"曲线「{curve.Code}」未配置波形判据",
                    $"曲线「{curve.Code} {curve.Name}」（{curve.PointCount} 点）未启用任何波形判据，只能记录波形，无法自动拦截波形异常。",
                    "为该曲线配置至少一条波形判据（峰值、面积、斜率等），用于拦截点位值在限内但波形异常的产品。",
                    [new StationHealthAction("定位曲线", StationHealthActionKinds.EditCurve, curve.Code, 2, curve.Id > 0 ? curve.Id : null)],
                    CurveCode: curve.Code));
            }
        }
    }

    private static void BuildDataStorageFindings(
        Station target,
        StationTrialResult? trial,
        List<StationHealthFinding> findings)
    {
        var fileTags = target.Tags
            .Where(tag => tag is not null && tag.Enabled && tag.Source == TagDataSource.JsonFile)
            .ToList();
        if (fileTags.Count == 0)
        {
            if (!target.Tags.Any(tag => tag is not null && tag.Enabled && tag.Source == TagDataSource.Plc)
                && findings.Count == 0)
            {
                // 计算点位只依赖同站其他点位，不依赖外部数据文件；保持「无外部文件依赖」的通过说明。
            }

            return;
        }

        var kind = target.DataFileFormat == DataFileFormat.Csv ? "CSV" : "JSON";
        var path = string.IsNullOrWhiteSpace(target.DataFilePath) ? "（未配置）" : target.DataFilePath.Trim();
        if (trial is null)
        {
            AddFinding(findings, new StationHealthFinding(
                StationHealthCheckKeys.DataStorage,
                StationHealthGrade.Unverified,
                "文件源数据尚未验证",
                $"存在 {fileTags.Count} 个文件源点位（{string.Join("、", fileTags.Select(tag => tag.Name).Take(3))}{(fileTags.Count > 3 ? " 等" : "")}），数据取自 {kind} 文件「{path}」，尚未通过样本或试读验证字段与格式。",
                "点击「试读一次」验证数据文件；或在「点位」页签重新选择样本，核对表头/字段名与数据格式。",
                [
                    new StationHealthAction("试读验证", StationHealthActionKinds.TrialRead, "trial", 1),
                    new StationHealthAction("定位数据文件路径", StationHealthActionKinds.LocateField, "dataPath", 1)
                ]));
            return;
        }

        if (!trial.Ok)
        {
            AddFinding(findings, new StationHealthFinding(
                StationHealthCheckKeys.DataStorage,
                StationHealthGrade.Unverified,
                "文件源数据尚未验证",
                $"最近一次试读未成功（{trial.Error}），无法确认 {fileTags.Count} 个文件源点位能从 {kind} 文件「{path}」读取。",
                "解决试读阻塞原因后重新点击「试读一次」，或在点位页签重新选择样本文件核对字段。",
                [new StationHealthAction("试读验证", StationHealthActionKinds.TrialRead, "trial", 1)]));
            return;
        }

        foreach (var tag in fileTags)
        {
            var read = FindTrialTag(trial, tag);
            if (read is null)
            {
                AddFinding(findings, new StationHealthFinding(
                    StationHealthCheckKeys.DataStorage,
                    StationHealthGrade.Unverified,
                    $"文件源点位「{tag.Name}」待验证",
                    $"最近一次试读没有返回文件源点位「{tag.Name}」的结果。",
                    "确认点位启用并重新试读，或在点位页签选择样本文件核对字段。",
                    [
                        new StationHealthAction("试读验证", StationHealthActionKinds.TrialRead, "trial", 1),
                        new StationHealthAction("定位点位", StationHealthActionKinds.EditTag, tag.Name, 1, tag.Id > 0 ? tag.Id : null)
                    ],
                    tag.Name));
            }
            else if (read.ReadFailed)
            {
                AddFinding(findings, new StationHealthFinding(
                    StationHealthCheckKeys.DataStorage,
                    StationHealthGrade.MustFix,
                    $"文件源点位「{tag.Name}」试读未读到数据",
                    $"点位「{tag.Name}」从 {kind} 文件「{path}」读取失败，可能是字段名/表头不存在、样本格式不符或文件不可读。",
                    "在「点位」页签重新选择样本并核对字段名/表头；必要时修正数据文件路径或文件格式后重新试读。",
                    [
                        new StationHealthAction("定位点位", StationHealthActionKinds.EditTag, tag.Name, 1, tag.Id > 0 ? tag.Id : null),
                        new StationHealthAction("定位数据文件路径", StationHealthActionKinds.LocateField, "dataPath", 1)
                    ],
                    tag.Name));
            }
        }
    }

    private static void BuildMesFindings(
        Station target,
        IReadOnlyList<Station> allStations,
        SystemSettings settings,
        List<StationHealthFinding> findings)
    {
        if (!settings.MesEnabled)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(settings.MesEndpoint))
        {
            AddFinding(findings, new StationHealthFinding(
                StationHealthCheckKeys.Mes,
                StationHealthGrade.MustFix,
                "MES 端点未配置",
                "已启用 MES 出站，但系统设置里没有配置 MES 端点，末站无法上报采集结果。",
                "前往系统设置填写 MES 端点与回执配置；未启用 MES 时可忽略本项。",
                [new StationHealthAction("打开系统设置", StationHealthActionKinds.OpenUrl, "/settings")]));
        }

        var lineStations = allStations.Where(station => station is not null && station.Id != target.Id).ToList();
        lineStations.Add(target);
        var lastStations = lineStations.Where(station => station.Enabled && station.IsLastStation).ToList();
        if (lastStations.Count == 0)
        {
            AddFinding(findings, new StationHealthFinding(
                StationHealthCheckKeys.Mes,
                StationHealthGrade.MustFix,
                "MES 末站映射缺失",
                "已启用 MES 出站，但启用工站中没有指定末站，无法绑定 MES 映射。",
                "在需要上报的工站「握手」页签 → 线体角色中打开「末站」，并确保只保留一个末站。",
                [new StationHealthAction("定位线体角色", StationHealthActionKinds.OpenTab, null, 0)]));
        }
        else if (lastStations.Count > 1)
        {
            AddFinding(findings, new StationHealthFinding(
                StationHealthCheckKeys.Mes,
                StationHealthGrade.MustFix,
                "MES 末站不唯一",
                $"已启用 MES 出站，但启用工站中有 {lastStations.Count} 个末站（{string.Join("、", lastStations.Select(s => string.IsNullOrWhiteSpace(s.Code) ? $"#{s.Id}" : s.Code))}），MES 映射归属不明确。",
                "只保留一个启用工站的「末站」开关，其余工站关闭末站。",
                [new StationHealthAction("定位线体角色", StationHealthActionKinds.OpenTab, null, 0)]));
        }

        if (target.Enabled && target.IsLastStation)
        {
            if (string.IsNullOrWhiteSpace(target.Code))
            {
                AddFinding(findings, new StationHealthFinding(
                    StationHealthCheckKeys.Mes,
                    StationHealthGrade.MustFix,
                    "末站缺少编码",
                    "末站没有填写工站编码，无法生成 MES 映射。",
                    "填写工站编码并保存后再验证 MES 映射。",
                    [new StationHealthAction("定位工站编码", StationHealthActionKinds.LocateField, "code")]));
            }

            if (string.IsNullOrWhiteSpace(target.Name))
            {
                AddFinding(findings, new StationHealthFinding(
                    StationHealthCheckKeys.Mes,
                    StationHealthGrade.MustFix,
                    "末站缺少名称",
                    "末站没有填写工站名称，无法生成 MES 映射。",
                    "填写工站名称并保存后再验证 MES 映射。",
                    [new StationHealthAction("定位工站名称", StationHealthActionKinds.LocateField, "name")]));
            }
        }
    }

    private static List<StationHealthFinding> BuildConflictFindings(
        PlcConnection plc,
        Station target,
        IReadOnlyList<Station> allStations,
        IReadOnlyList<PlcAddressUsage> ownUsages,
        IReadOnlyList<PlcAddressUsage> peerUsages,
        IReadOnlyList<PlcAddressUsage> heartbeatUsages,
        IReadOnlyList<PlcAddressOccupancy> reservedOccupancies,
        HashSet<string> conflictTagNames)
    {
        var findings = new List<StationHealthFinding>();
        var entries = new List<(PlcAddressUsage Usage, bool Own)>();
        entries.AddRange(ownUsages.Select(usage => (usage, true)));
        entries.AddRange(peerUsages.Select(usage => (usage, false)));
        entries.AddRange(heartbeatUsages.Select(usage => (usage, false)));
        var blockers = entries.Select(item => item.Usage.Occupancy)
            .Concat(reservedOccupancies)
            .Where(occupancy => occupancy is not null)
            .ToList();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var brand = plc.Brand;

        for (var i = 0; i < entries.Count; i++)
        {
            for (var j = i + 1; j < entries.Count; j++)
            {
                var left = entries[i];
                var right = entries[j];
                if (!left.Own && !right.Own)
                {
                    continue;
                }

                if (!left.Usage.Occupancy.Overlaps(right.Usage.Occupancy))
                {
                    continue;
                }

                // 两条设备报警如果落在同一个字的不同位（如 D500.0 与 D500.1），属于推荐的单字打包读取，不判冲突。
                if (left.Usage.Category == "设备报警" && right.Usage.Category == "设备报警"
                    && AreDistinctBitsInSameWord(brand, target, allStations, left.Usage, right.Usage))
                {
                    continue;
                }

                if (!TryOverlapText(brand, left.Usage.Occupancy, right.Usage.Occupancy, out var overlapText))
                {
                    overlapText = right.Usage.Occupancy.StartText;
                }

                var (movable, movableOwn, anchor, anchorOwn) = ChooseMovable(
                    left.Usage, left.Own, right.Usage, right.Own, target);
                if (!movableOwn)
                {
                    // 总是从当前工站自己的配置项入手给出可操作建议；若双方均不属当前工站则跳过（不会发生）。
                    (movable, movableOwn, anchor, anchorOwn) = (right.Usage, right.Own, left.Usage, left.Own);
                }

                var signature = $"{movable.Category}|{movable.Name}|{movable.Occupancy.RangeText}|{anchor.Category}|{anchor.Name}|{anchor.Occupancy.RangeText}";
                if (!seen.Add(signature))
                {
                    continue;
                }

                if (movableOwn && movable.Category == "点位" && !string.IsNullOrWhiteSpace(movable.Name))
                {
                    conflictTagNames.Add(movable.Name);
                }

                if (anchorOwn && anchor.Category == "点位" && !string.IsNullOrWhiteSpace(anchor.Name))
                {
                    conflictTagNames.Add(anchor.Name);
                }

                var reason = BuildConflictReason(brand, movable, movableOwn, anchor, anchorOwn, overlapText);
                var requiredWords = Math.Max(movable.Occupancy.WordCount, 4);
                var stride = movable.Occupancy.OffsetUnit == OffsetUnit.Byte ? 2 : 1;
                var startOffset = Math.Max(movable.Occupancy.EndOffset, anchor.Occupancy.EndOffset) + stride;
                var freeText = FindFreeRangeText(brand, movable.Occupancy, requiredWords, startOffset, blockers);
                var movableName = movable.Category == "点位"
                    ? (string.IsNullOrWhiteSpace(movable.Name) ? "点位" : movable.Name)
                    : UsageLabel(movable);
                var suggestionSubject = movable.Category == "点位" ? $"建议检查{movableName}地址" : $"建议检查{movableName}";
                var suggestion = freeText is null
                    ? $"{suggestionSubject}，当前存储区域没有足够的连续空闲地址。请释放地址或更换存储区域后重试。"
                    : $"{suggestionSubject}，当前配置中 {freeText} 未被占用。可考虑改用该范围，调整前请与 PLC 程序核对。";

                var actions = new List<StationHealthAction>();
                if (movableOwn && movable.Category == "点位")
                {
                    actions.Add(new StationHealthAction(
                        "定位冲突点位",
                        StationHealthActionKinds.EditTag,
                        movable.Name,
                        1,
                        movable.TagId));
                }
                else if (movable.Category == "曲线数据区域")
                {
                    actions.Add(new StationHealthAction(
                        "定位曲线配置",
                        StationHealthActionKinds.OpenTab,
                        null,
                        2));
                }
                else if (movableOwn && movable.Category == "设备报警")
                {
                    var alarm = target.Alarms.FirstOrDefault(a =>
                        string.Equals(a.Name, movable.Name, StringComparison.OrdinalIgnoreCase));
                    actions.Add(new StationHealthAction(
                        "定位报警",
                        StationHealthActionKinds.EditAlarm,
                        movable.Name,
                        3,
                        alarm is { Id: > 0 } ? alarm.Id : null));
                }
                else
                {
                    actions.Add(new StationHealthAction(
                        "定位配置项",
                        StationHealthActionKinds.LocateField,
                        FieldForFixedCategory(movable.Category),
                        FieldTabForFixedCategory(movable.Category)));
                }

                actions.Add(new StationHealthAction("查看地址地图", StationHealthActionKinds.OpenUrl, "/plc-address-map"));
                findings.Add(new StationHealthFinding(
                    StationHealthCheckKeys.AddressConflict,
                    StationHealthGrade.MustFix,
                    $"地址重叠：{ShortUsageLabel(movable)} 与 {ShortUsageLabel(anchor)}（{overlapText}）",
                    reason,
                    suggestion,
                    actions,
                    movableOwn && movable.Category == "点位" ? movable.Name : null));
            }
        }

        return findings;
    }

    private static (PlcAddressUsage Movable, bool MovableOwn, PlcAddressUsage Anchor, bool AnchorOwn) ChooseMovable(
        PlcAddressUsage left,
        bool leftOwn,
        PlcAddressUsage right,
        bool rightOwn,
        Station target)
    {
        var leftIsOwnPoint = leftOwn && left.Category == "点位";
        var rightIsOwnPoint = rightOwn && right.Category == "点位";
        if (leftIsOwnPoint && !rightIsOwnPoint)
        {
            return (left, true, right, rightOwn);
        }

        if (rightIsOwnPoint && !leftIsOwnPoint)
        {
            return (right, true, left, leftOwn);
        }

        if (leftOwn && !rightOwn)
        {
            return (left, true, right, false);
        }

        if (rightOwn && !leftOwn)
        {
            return (right, true, left, false);
        }

        // 两边都属于当前工站：把起始更靠后、或占用更窄的条目作为建议调整对象。
        if (right.Occupancy.StartOffset > left.Occupancy.StartOffset)
        {
            return (right, rightOwn, left, leftOwn);
        }

        if (left.Occupancy.StartOffset > right.Occupancy.StartOffset)
        {
            return (left, leftOwn, right, rightOwn);
        }

        return left.Occupancy.WordCount <= right.Occupancy.WordCount
            ? (left, leftOwn, right, rightOwn)
            : (right, rightOwn, left, leftOwn);
    }

    private static string BuildConflictReason(
        PlcBrand brand,
        PlcAddressUsage movable,
        bool movableOwn,
        PlcAddressUsage anchor,
        bool anchorOwn,
        string overlapText)
    {
        string LabelOf(PlcAddressUsage usage, bool own)
        {
            var label = UsageLabel(usage);
            return own || string.IsNullOrWhiteSpace(usage.StationCode) ? label : $"工站 {usage.StationCode} 的{label}";
        }

        var anchorLabel = LabelOf(anchor, anchorOwn);
        var movableLabel = LabelOf(movable, movableOwn);
        var anchorRange = OccupiedListText(brand, anchor.Occupancy);
        var movableRange = OccupiedListText(brand, movable.Occupancy);
        var movableVerb = movable.Category == "点位" ? "同时使用" : "使用";
        var anchorHasType = !string.IsNullOrWhiteSpace(anchor.TypeText) && anchor.TypeText != "—";
        var anchorPrefix = anchor.Category == "点位"
            ? $"{anchor.Occupancy.StartText} 配置为 {anchor.TypeText}，占用 {anchorRange}。"
            : anchorHasType
                ? $"{anchorLabel}（{anchor.TypeText}）占用 {anchorRange}。"
                : $"{anchorLabel}占用 {anchorRange}。";
        return $"{anchorPrefix}{movableLabel}{movableVerb} {movableRange}，重叠范围 {overlapText}。";
    }

    private static string OccupiedListText(PlcBrand brand, PlcAddressOccupancy occupancy)
    {
        if (occupancy.WordCount is <= 1 or > 8)
        {
            return occupancy.RangeText;
        }

        var stride = occupancy.OffsetUnit == OffsetUnit.Byte ? 2 : 1;
        return string.Join("、", Enumerable.Range(0, occupancy.WordCount)
            .Select(index => PlcAddressOccupancy.FormatOffset(
                brand, occupancy.Area, occupancy.StartOffset + index * stride, occupancy.OffsetUnit)));
    }

    private static string? FindFreeRangeText(
        PlcBrand brand,
        PlcAddressOccupancy movable,
        int requiredWords,
        int startOffset,
        IReadOnlyList<PlcAddressOccupancy> blockers)
    {
        var unit = movable.OffsetUnit;
        var stride = unit == OffsetUnit.Byte ? 2 : 1;
        var range = PlcAddressRanges.For(brand, movable.Area);
        var maxOffset = range?.MaxOffset ?? int.MaxValue;
        var relevant = blockers
            .Where(blocker => string.Equals(blocker.Area, movable.Area, StringComparison.OrdinalIgnoreCase)
                              && blocker.OffsetUnit == unit)
            .OrderBy(blocker => blocker.StartOffset)
            .ToList();

        var candidate = startOffset;
        if (candidate <= maxOffset)
        {
            var found = ScanFreeBlock(brand, movable.Area, unit, stride, requiredWords, candidate, maxOffset, relevant);
            if (found is not null)
            {
                return found;
            }
        }

        // 冲突位于区域末尾时，再从头寻找第一段可容纳的连续空闲区。
        if (range is not null)
        {
            return ScanFreeBlock(brand, movable.Area, unit, stride, requiredWords, range.MinOffset, maxOffset, relevant);
        }

        return null;
    }

    private static string? ScanFreeBlock(
        PlcBrand brand,
        string area,
        OffsetUnit unit,
        int stride,
        int requiredWords,
        int startOffset,
        int maxOffset,
        IReadOnlyList<PlcAddressOccupancy> blockers)
    {
        var candidate = startOffset;
        while (candidate <= maxOffset)
        {
            var blocker = blockers
                .Where(item => item.EndOffset >= candidate)
                .OrderBy(item => item.StartOffset)
                .ThenBy(item => item.EndOffset)
                .FirstOrDefault();
            if (blocker is null)
            {
                var lastEnd = candidate + (requiredWords - 1) * stride;
                return lastEnd <= maxOffset
                    ? FormatRange(brand, area, candidate, lastEnd, unit)
                    : null;
            }

            if (blocker.StartOffset > candidate)
            {
                var availableWords = (blocker.StartOffset - candidate) / stride;
                if (availableWords >= requiredWords)
                {
                    var end = candidate + (requiredWords - 1) * stride;
                    return FormatRange(brand, area, candidate, end, unit);
                }
            }

            candidate = Math.Max(candidate, blocker.EndOffset + stride);
        }

        return null;
    }

    private static string FormatRange(PlcBrand brand, string area, int startOffset, int endOffset, OffsetUnit unit)
    {
        if (PlcAddressOccupancy.TryCreateSpan(brand, area, startOffset, endOffset, unit, template: null, out var span))
        {
            return span.RangeText;
        }

        var start = PlcAddressOccupancy.FormatOffset(brand, area, startOffset, unit);
        var end = PlcAddressOccupancy.FormatOffset(brand, area, endOffset, unit);
        return startOffset == endOffset ? start : $"{start}～{end}";
    }

    private static bool TryOverlapText(
        PlcBrand brand,
        PlcAddressOccupancy left,
        PlcAddressOccupancy right,
        out string text)
    {
        text = "";
        if (!string.Equals(left.Area, right.Area, StringComparison.OrdinalIgnoreCase)
            || left.OffsetUnit != right.OffsetUnit)
        {
            return false;
        }

        var start = Math.Max(left.StartOffset, right.StartOffset);
        var end = Math.Min(left.EndOffset, right.EndOffset);
        if (end < start)
        {
            return false;
        }

        text = FormatRange(brand, left.Area, start, end, left.OffsetUnit);
        return true;
    }

    private static string UsageLabel(PlcAddressUsage usage)
    {
        if (usage.Category == "点位")
        {
            return $"点位「{usage.Name}」";
        }

        return string.IsNullOrWhiteSpace(usage.Name)
            ? usage.Category
            : $"{usage.Category}「{usage.Name}」";
    }

    private static string ShortUsageLabel(PlcAddressUsage usage)
        => usage.Category == "点位" ? $"点位「{usage.Name}」" : usage.Category;

    private static string FieldForFixedCategory(string category) => category switch
    {
        "触发 / 响应地址" => "trigger",
        "设备状态地址" => "deviceState",
        "托盘码地址" => "pallet",
        "有料地址" => "occupied",
        "确认请求地址" or "确认响应地址" or "事件号地址" => "trigger",
        "曲线数据区域" => "trigger",
        _ => "trigger"
    };

    private static int FieldTabForFixedCategory(string category) => category switch
    {
        "曲线数据区域" => 2,
        "设备报警" => 3,
        _ => 0
    };

    private static bool AreDistinctBitsInSameWord(
        PlcBrand brand,
        Station target,
        IReadOnlyList<Station> allStations,
        PlcAddressUsage leftUsage,
        PlcAddressUsage rightUsage)
    {
        string? FindAddress(PlcAddressUsage usage)
        {
            var sourceStation = string.IsNullOrWhiteSpace(usage.StationCode)
                ? target
                : allStations.FirstOrDefault(s => string.Equals(s.Code, usage.StationCode, StringComparison.OrdinalIgnoreCase));
            return sourceStation?.Alarms
                .FirstOrDefault(a => string.Equals(a.Name, usage.Name, StringComparison.OrdinalIgnoreCase))
                ?.PlcAddress;
        }

        var leftAddr = FindAddress(leftUsage);
        var rightAddr = FindAddress(rightUsage);
        if (string.IsNullOrWhiteSpace(leftAddr) || string.IsNullOrWhiteSpace(rightAddr))
        {
            return false;
        }

        if (!PlcAddressValidator.TryValidateBitOrWord(brand, leftAddr, out var leftParsed, out _)
            || !PlcAddressValidator.TryValidateBitOrWord(brand, rightAddr, out var rightParsed, out _))
        {
            return false;
        }

        if (!leftParsed.IsBit || !rightParsed.IsBit)
        {
            return false;
        }

        var range = PlcAddressRanges.For(brand, leftParsed.Area);
        return range is { IsBitArea: false } && leftParsed.BitIndex != rightParsed.BitIndex;
    }

    private static void BuildDeviceStateFindings(
        Station target,
        PlcConnection? plc,
        StationTrialResult? trial,
        List<StationHealthFinding> findings)
    {
        if (string.IsNullOrWhiteSpace(target.DeviceStateAddress))
        {
            return;
        }

        if (plc is null
            || !PlcAddressValidator.TryValidate(plc.Brand, target.DeviceStateAddress, out _, out _))
        {
            return;
        }

        if (trial is null)
        {
            AddFinding(findings, new StationHealthFinding(
                StationHealthCheckKeys.Basic,
                StationHealthGrade.Unverified,
                "设备状态地址待试读验证",
                $"已配置设备状态地址「{target.DeviceStateAddress.Trim()}」（Int16，{StationDeviceStateMap.Describe(target.DeviceStateMapJson)}），尚未通过试读确认能否正常读回状态码。",
                "点击「试读一次」确认读回的寄存器值能按本站映射解释。",
                [
                    new StationHealthAction("试读验证", StationHealthActionKinds.TrialRead, "trial", 0),
                    new StationHealthAction("定位设备状态地址", StationHealthActionKinds.LocateField, "deviceState", 0)
                ]));
            return;
        }

        if (!trial.Ok)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(trial.DeviceStateError))
        {
            AddFinding(findings, new StationHealthFinding(
                StationHealthCheckKeys.Basic,
                StationHealthGrade.MustFix,
                "设备状态地址试读失败",
                $"设备状态地址「{target.DeviceStateAddress.Trim()}」试读失败：{trial.DeviceStateError}",
                "检查该 Int16 字地址是否存在越界或连接异常，修正后重新试读。",
                [
                    new StationHealthAction("定位设备状态地址", StationHealthActionKinds.LocateField, "deviceState", 0),
                    new StationHealthAction("重新试读", StationHealthActionKinds.TrialRead, "trial", 0)
                ]));
        }
        else if (trial.DeviceStateCode is { } code && !StationDeviceStateRules.TryDecode(code, target.DeviceStateMapJson, out _))
        {
            AddFinding(findings, new StationHealthFinding(
                StationHealthCheckKeys.Basic,
                StationHealthGrade.Suggestion,
                $"设备状态寄存器读到未定义状态码 {code}",
                $"当前设备状态地址「{target.DeviceStateAddress.Trim()}」读回值为 {code}（{trial.DeviceStateRawText}），不在本站映射（{StationDeviceStateMap.Describe(target.DeviceStateMapJson)}）内。",
                "请在工站配置里补上该 PLC 码的映射，或与 PLC 程序核对状态码定义。",
                [new StationHealthAction("定位设备状态地址", StationHealthActionKinds.LocateField, "deviceState", 0)]));
        }
    }

    private static void BuildAlarmFindings(
        Station target,
        PlcConnection? plc,
        StationTrialResult? trial,
        List<StationHealthFinding> findings)
    {
        var directAlarms = target.Alarms
            .Where(a => a is not null && a.Enabled && !string.IsNullOrWhiteSpace(a.PlcAddress))
            .ToList();
        if (directAlarms.Count == 0)
        {
            return;
        }

        // 若启用了 >= 3 条离散纯位报警（如 M10、M11、M12），提示可用字内位（如 D500.0..D500.15）合并成单次 PLC 字读。
        if (plc is not null)
        {
            var pureBitCount = directAlarms.Count(a =>
                PlcAddressValidator.TryValidateBitOrWord(plc.Brand, a.PlcAddress, out var parsed, out _)
                && parsed.IsBit
                && PlcAddressRanges.For(plc.Brand, parsed.Area) is { IsBitArea: true });
            if (pureBitCount >= 3)
            {
                AddFinding(findings, new StationHealthFinding(
                    StationHealthCheckKeys.Alarms,
                    StationHealthGrade.Suggestion,
                    $"可考虑将 {pureBitCount} 条离散位报警合并为字内位读取",
                    $"当前工站配置了 {pureBitCount} 条独立纯位地址报警，每次轮询需逐位发送 PLC 读取请求；而同一字内位（如 D500.0～D500.15）会自动合并成 1 次字读取。",
                    "若 PLC 程序方便映射，建议将多条报警位汇总到连续状态字中按字内位读取，降低总线占用；当前配置仍可正常工作。",
                    [new StationHealthAction("定位到报警页签", StationHealthActionKinds.OpenTab, null, 3)]));
            }
        }

        if (trial is null)
        {
            var first = directAlarms[0];
            AddFinding(findings, new StationHealthFinding(
                StationHealthCheckKeys.Alarms,
                StationHealthGrade.Unverified,
                $"{directAlarms.Count} 条 PLC 设备报警待试读验证",
                $"已启用 {directAlarms.Count} 条直连 PLC 地址报警（如「{first.Name}」{first.PlcAddress}），尚未通过试读确认读回值与触发电平。",
                "点击「试读一次」查看各报警位当前 True/False 与触发状态，也可在编辑弹窗内单点试读。",
                [
                    new StationHealthAction("试读验证", StationHealthActionKinds.TrialRead, "trial", 3),
                    new StationHealthAction("定位到报警页签", StationHealthActionKinds.OpenTab, null, 3)
                ]));
            return;
        }

        if (!trial.Ok)
        {
            return;
        }

        foreach (var alarm in directAlarms)
        {
            var read = trial.DeviceAlarms.FirstOrDefault(item =>
                string.Equals(item.Name, alarm.Name, StringComparison.OrdinalIgnoreCase));
            if (read is null)
            {
                AddFinding(findings, new StationHealthFinding(
                    StationHealthCheckKeys.Alarms,
                    StationHealthGrade.Unverified,
                    $"报警「{alarm.Name}」待试读验证",
                    $"最近一次试读未包含新加/修改的 PLC 报警「{alarm.Name}」（{alarm.PlcAddress}）。",
                    "重新点击「试读一次」确认地址可读。",
                    [
                        new StationHealthAction("试读验证", StationHealthActionKinds.TrialRead, "trial", 3),
                        new StationHealthAction("定位报警", StationHealthActionKinds.EditAlarm, alarm.Name, 3, alarm.Id > 0 ? alarm.Id : null)
                    ]));
            }
            else if (!string.IsNullOrWhiteSpace(read.Error))
            {
                AddFinding(findings, new StationHealthFinding(
                    StationHealthCheckKeys.Alarms,
                    StationHealthGrade.MustFix,
                    $"报警「{alarm.Name}」试读失败",
                    $"报警「{alarm.Name}」（地址 {alarm.PlcAddress}）试读失败：{read.Error}",
                    "检查位/字地址写法及 PLC 中对应继电器/DB 块是否存在，修正后重新试读。",
                    [
                        new StationHealthAction("定位报警", StationHealthActionKinds.EditAlarm, alarm.Name, 3, alarm.Id > 0 ? alarm.Id : null),
                        new StationHealthAction("重新试读", StationHealthActionKinds.TrialRead, "trial", 3)
                    ]));
            }
        }
    }

    private static string FormatTagTypeLabel(TagDefinition tag)
        => tag.DataType == PlcDataType.String && tag.Length > 0
            ? $"{DisplayLabels.DataType(tag.DataType)}[{tag.Length}]"
            : DisplayLabels.DataType(tag.DataType);

    private static StationTrialTag? FindTrialTag(StationTrialResult trial, TagDefinition tag)
        => trial.Tags.FirstOrDefault(item => string.Equals(item.Name, tag.Name, StringComparison.OrdinalIgnoreCase))
           ?? trial.Tags.FirstOrDefault(item =>
               !string.IsNullOrWhiteSpace(tag.Address)
               && string.Equals(item.Address, tag.Address, StringComparison.OrdinalIgnoreCase));

    private static void AddFinding(List<StationHealthFinding> findings, StationHealthFinding finding)
    {
        if (findings.Any(item => item.Grade == finding.Grade
                                 && string.Equals(item.Title, finding.Title, StringComparison.Ordinal)
                                 && string.Equals(item.Reason, finding.Reason, StringComparison.Ordinal)))
        {
            return;
        }

        findings.Add(finding);
    }

    private static StationHealthCheck BuildCheck(
        string key,
        string name,
        List<StationHealthFinding> findings,
        bool notEnabled = false,
        string? passedSummary = null,
        string? notEnabledSummary = null)
    {
        var ordered = findings
            .OrderBy(finding => (int)finding.Grade)
            .ThenBy(finding => finding.Title, StringComparer.Ordinal)
            .ToList();
        if (notEnabled)
        {
            return new StationHealthCheck(
                key,
                name,
                StationHealthCheckState.NotEnabled,
                "⚪ 未启用",
                notEnabledSummary ?? "未启用",
                ordered);
        }

        var mustFix = ordered.Count(finding => finding.Grade == StationHealthGrade.MustFix);
        var suggestion = ordered.Count(finding => finding.Grade == StationHealthGrade.Suggestion);
        var unverified = ordered.Count(finding => finding.Grade == StationHealthGrade.Unverified);
        if (mustFix > 0)
        {
            var status = key == StationHealthCheckKeys.AddressConflict
                ? $"🔴 {mustFix} 项冲突"
                : $"🔴 {mustFix} 项必须修复";
            return new StationHealthCheck(key, name, StationHealthCheckState.MustFix, status,
                ordered[0].Title, ordered);
        }

        if (suggestion > 0)
        {
            return new StationHealthCheck(key, name, StationHealthCheckState.Suggestion,
                $"🟡 {suggestion} 项建议优化", ordered[0].Title, ordered);
        }

        if (unverified > 0)
        {
            return new StationHealthCheck(key, name, StationHealthCheckState.Unverified,
                $"🟡 {unverified} 项待检查", ordered[0].Title, ordered);
        }

        return new StationHealthCheck(key, name, StationHealthCheckState.Passed, "🟢 正常",
            passedSummary ?? "检查通过", ordered);
    }

    private static string ClassifyIssue(StationConfigIssue issue)
    {
        var category = issue.Category;
        if (category == "点位" || category == "计算点位" || category == "限值")
        {
            return StationHealthCheckKeys.Points;
        }

        if (category == "曲线")
        {
            return StationHealthCheckKeys.Curves;
        }

        if (category == "报警")
        {
            return StationHealthCheckKeys.Alarms;
        }

        if (category == "配方覆盖")
        {
            return StationHealthCheckKeys.Recipes;
        }

        if (category == "依赖")
        {
            return StationHealthCheckKeys.DataStorage;
        }

        if (category == "握手协议" || category == "线体角色")
        {
            return StationHealthCheckKeys.TriggerAddress;
        }

        if (category == "采集策略" || category == "基本参数")
        {
            var message = issue.Message;
            if (message.Contains("触发", StringComparison.Ordinal) || message.Contains("托盘码", StringComparison.Ordinal))
            {
                return StationHealthCheckKeys.TriggerAddress;
            }

            return StationHealthCheckKeys.Basic;
        }

        if (category == "地址/类型")
        {
            var message = issue.Message;
            if (message.Contains("曲线", StringComparison.Ordinal))
            {
                return StationHealthCheckKeys.Curves;
            }

            if (message.Contains("心跳", StringComparison.Ordinal))
            {
                return StationHealthCheckKeys.PlcCommunication;
            }

            if (message.Contains("触发", StringComparison.Ordinal)
                || message.Contains("托盘码", StringComparison.Ordinal)
                || message.Contains("有料", StringComparison.Ordinal)
                || message.Contains("确认", StringComparison.Ordinal)
                || message.Contains("事件号", StringComparison.Ordinal))
            {
                return StationHealthCheckKeys.TriggerAddress;
            }

            return StationHealthCheckKeys.Points;
        }

        return StationHealthCheckKeys.Basic;
    }

    private static string IssueTitle(StationConfigIssue issue)
    {
        var message = issue.Message.Replace("\r", "", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        if (message.Length > 34)
        {
            message = message[..34] + "…";
        }

        return $"{issue.Category}：{message}";
    }

    private static string SuggestForIssue(StationConfigIssue issue, string key)
    {
        var message = issue.Message;
        if (message.Contains("限值反向", StringComparison.Ordinal)
            || message.Contains("限值互相矛盾", StringComparison.Ordinal)
            || message.Contains("限值矛盾", StringComparison.Ordinal)
            || message.Contains("限值反向", StringComparison.Ordinal))
        {
            return "修正规格上下限与预警上下限，确保下限不大于上限，且预警限值位于规格限值之内。";
        }

        if (message.Contains("重复", StringComparison.Ordinal))
        {
            return "修改重复项，确保同一工站内点位名称、曲线编码、报警名称唯一，工站编码与顺序不与其他工站冲突。";
        }

        if (message.Contains("字符串", StringComparison.Ordinal) && message.Contains("长度", StringComparison.Ordinal))
        {
            return "将字符串长度设置为大于 0 的字数（如 16 或 32），避免采集时解码为空串。";
        }

        if (message.Contains("未填写地址", StringComparison.Ordinal) || message.Contains("地址不能为空", StringComparison.Ordinal))
        {
            if (key == StationHealthCheckKeys.TriggerAddress)
            {
                return "填写触发 / 回写地址（如 D1000）并确认触发值，或切换为不需要 PLC 触发的采集策略。";
            }

            return "为启用点位填写有效地址（PLC 字地址或文件字段名），不需要的点位可停用或删除。";
        }

        if (message.Contains("表达式", StringComparison.Ordinal))
        {
            return "为计算点位填写数学表达式，并确保引用的同站点位存在且已启用。";
        }

        if (message.Contains("标定", StringComparison.Ordinal) || message.Contains("无效值", StringComparison.Ordinal) || message.Contains("小数精度", StringComparison.Ordinal))
        {
            return "打开点位编辑对话框，按校验提示修正多点标定、无效值规则或小数精度。";
        }

        if (message.Contains("数据文件路径", StringComparison.Ordinal))
        {
            return "在「点位」页签填写数据文件路径，或点击右侧「选择」指定数据文件。";
        }

        if (key == StationHealthCheckKeys.Curves)
        {
            return "修正曲线编码、点数、序列角色与起始地址/范围，确保与当前 PLC 品牌能力匹配。";
        }

        if (key == StationHealthCheckKeys.Recipes)
        {
            return "到型号配方页检查该型号覆盖点位的限值，确保覆盖后上下限不矛盾。";
        }

        if (key == StationHealthCheckKeys.Alarms)
        {
            return "修正报警名称、关联点位与触发阈值，确保报警能按预期判定。";
        }

        if (key == StationHealthCheckKeys.TriggerAddress)
        {
            return "按当前 PLC 品牌示例修正触发 / 握手 / 托盘码地址为合法字地址，并确保握手协议字段完整。";
        }

        if (key == StationHealthCheckKeys.DataStorage)
        {
            return "在「点位」页签完善数据文件路径、格式与样本设置后重新试读验证。";
        }

        if (key == StationHealthCheckKeys.Basic)
        {
            return "修正工站基本参数（编码、名称、产线顺序、线体角色或采集策略）后再保存。";
        }

        return "根据提示修改对应配置项，保存前可先点击相关按钮定位。";
    }

    private static IReadOnlyList<StationHealthAction> ActionsForIssue(
        StationConfigIssue issue,
        string key,
        Station target,
        IReadOnlyList<Recipe> recipes)
    {
        var actions = new List<StationHealthAction>();
        var message = issue.Message;
        var tagName = ExtractTagName(message, target);
        if (tagName is not null && key == StationHealthCheckKeys.Points)
        {
            var tag = target.Tags.FirstOrDefault(item => string.Equals(item.Name, tagName, StringComparison.OrdinalIgnoreCase));
            actions.Add(new StationHealthAction(
                "定位点位",
                StationHealthActionKinds.EditTag,
                tagName,
                1,
                tag is { Id: > 0 } ? tag.Id : null));
        }

        if (key == StationHealthCheckKeys.Curves)
        {
            var curveCode = ExtractCurveCode(message, target);
            var curve = curveCode is null
                ? null
                : target.Curves.FirstOrDefault(item =>
                    string.Equals(item.Code, curveCode, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(item.Name, curveCode, StringComparison.OrdinalIgnoreCase));
            if (curve is not null)
            {
                actions.Add(new StationHealthAction(
                    "定位曲线",
                    StationHealthActionKinds.EditCurve,
                    curve.Code,
                    2,
                    curve.Id > 0 ? curve.Id : null));
            }
            else
            {
                actions.Add(new StationHealthAction("定位到曲线页签", StationHealthActionKinds.OpenTab, null, 2));
            }
        }

        if (key == StationHealthCheckKeys.Alarms)
        {
            actions.Add(new StationHealthAction("定位到报警页签", StationHealthActionKinds.OpenTab, null, 3));
        }

        if (key == StationHealthCheckKeys.DataStorage)
        {
            actions.Add(new StationHealthAction("定位数据文件路径", StationHealthActionKinds.LocateField, "dataPath", 1));
        }

        if (key == StationHealthCheckKeys.Recipes)
        {
            actions.Add(new StationHealthAction("查看型号配方", StationHealthActionKinds.OpenUrl, "/config/recipes"));
        }

        if (key == StationHealthCheckKeys.TriggerAddress)
        {
            var field = "trigger";
            var label = "定位触发地址";
            if (message.Contains("触发值", StringComparison.Ordinal))
            {
                field = "triggerValue";
                label = "定位触发值";
            }
            else if (message.Contains("托盘码长度", StringComparison.Ordinal))
            {
                field = "palletLength";
                label = "定位托盘码长度";
            }
            else if (message.Contains("托盘码", StringComparison.Ordinal))
            {
                field = "pallet";
                label = "定位托盘码地址";
            }
            else if (message.Contains("有料", StringComparison.Ordinal))
            {
                field = "occupied";
                label = "定位有料地址";
            }
            else if (message.Contains("确认", StringComparison.Ordinal) || message.Contains("事件号", StringComparison.Ordinal) || message.Contains("握手", StringComparison.Ordinal))
            {
                field = "trigger";
                label = "定位握手配置";
            }

            actions.Add(new StationHealthAction(label, StationHealthActionKinds.LocateField, field, 0));
        }

        if (key == StationHealthCheckKeys.Basic && message.Contains("设备状态", StringComparison.Ordinal))
        {
            actions.Add(new StationHealthAction("定位设备状态地址", StationHealthActionKinds.LocateField, "deviceState", 0));
        }

        if (key == StationHealthCheckKeys.PlcCommunication)
        {
            actions.Add(new StationHealthAction("定位 PLC 选择", StationHealthActionKinds.LocateField, "plc", 0));
            actions.Add(new StationHealthAction("查看 PLC 配置", StationHealthActionKinds.OpenUrl, "/config/plc"));
        }

        if (key == StationHealthCheckKeys.Basic)
        {
            var field = FieldForBasicMessage(message);
            if (field is not null)
            {
                actions.Add(new StationHealthAction("定位配置项", StationHealthActionKinds.LocateField, field, field is "code" or "name" or "plc" or "sequence" ? -1 : 0));
            }
            else
            {
                actions.Add(new StationHealthAction("定位到基本参数", StationHealthActionKinds.OpenTab, null, 0));
            }
        }

        if (actions.Count == 0)
        {
            var fallbackTab = key switch
            {
                StationHealthCheckKeys.Points => 1,
                StationHealthCheckKeys.Curves => 2,
                StationHealthCheckKeys.Alarms => 3,
                StationHealthCheckKeys.DataStorage => 1,
                _ => 0
            };
            actions.Add(new StationHealthAction("定位配置项", StationHealthActionKinds.OpenTab, null, fallbackTab));
        }

        return actions;
    }

    private static string? FieldForBasicMessage(string message)
    {
        if (message.Contains("工站编码", StringComparison.Ordinal) || message.Contains("编码", StringComparison.Ordinal) && message.Contains("工站", StringComparison.Ordinal))
        {
            return "code";
        }

        if (message.Contains("工站名称", StringComparison.Ordinal))
        {
            return "name";
        }

        if (message.Contains("产线顺序", StringComparison.Ordinal) || message.Contains("顺序", StringComparison.Ordinal))
        {
            return "sequence";
        }

        if (message.Contains("首站", StringComparison.Ordinal))
        {
            return "first";
        }

        if (message.Contains("末站", StringComparison.Ordinal))
        {
            return "last";
        }

        if (message.Contains("所属 PLC", StringComparison.Ordinal) || message.Contains("PLC 连接", StringComparison.Ordinal))
        {
            return "plc";
        }

        return null;
    }

    private static string? ExtractTagName(string message, Station target)
    {
        var match = Regex.Match(message, "点位(?:名称)?「([^」]+)」");
        if (match.Success)
        {
            return match.Groups[1].Value;
        }

        match = Regex.Match(message, @"点位\s+(?:\S+/)?(.+?)\s+地址非法");
        if (match.Success)
        {
            var name = match.Groups[1].Value.Trim();
            if (target.Tags.Any(tag => string.Equals(tag.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                return name;
            }
        }

        return target.Tags.FirstOrDefault(tag =>
            !string.IsNullOrWhiteSpace(tag.Name)
            && message.Contains($"点位「{tag.Name}」", StringComparison.OrdinalIgnoreCase))?.Name
               ?? target.Tags.FirstOrDefault(tag =>
                   !string.IsNullOrWhiteSpace(tag.Name)
                   && message.Contains($"点位 {tag.Name} ", StringComparison.OrdinalIgnoreCase))?.Name;
    }

    private static string? ExtractCurveCode(string message, Station target)
    {
        var match = Regex.Match(message, "曲线「([^」]+)」");
        if (match.Success)
        {
            return match.Groups[1].Value;
        }

        match = Regex.Match(message, @"曲线\s+(.+?)\s+的\s+\S+\s+(?:起始地址|地址范围)非法");
        if (match.Success)
        {
            var code = match.Groups[1].Value.Trim();
            if (target.Curves.Any(curve => string.Equals(curve.Code, code, StringComparison.OrdinalIgnoreCase)))
            {
                return code;
            }
        }

        return target.Curves.FirstOrDefault(curve =>
            !string.IsNullOrWhiteSpace(curve.Code)
            && message.Contains($"曲线 {curve.Code}", StringComparison.OrdinalIgnoreCase))?.Code
               ?? target.Curves.FirstOrDefault(curve =>
                   !string.IsNullOrWhiteSpace(curve.Name)
                   && message.Contains($"曲线「{curve.Name}」", StringComparison.OrdinalIgnoreCase))?.Code;
    }

    private static Station CloneWithOccupiedAddress(Station station, string? occupiedAddressOverride)
    {
        if (occupiedAddressOverride is null)
        {
            return station;
        }

        var currentOccupied = station.Positions?.FirstOrDefault(item => item.Index == 1)?.OccupiedAddress ?? "";
        if (string.Equals(currentOccupied, occupiedAddressOverride, StringComparison.Ordinal))
        {
            // 页面每次渲染都传入当前有料地址；未变化时不必深度克隆整站，避免实时健康检查拖慢编辑输入。
            return station;
        }

        var clone = ConfigChangeSummary.CloneEntity(station);
        var position = clone.Positions.FirstOrDefault(item => item.Index == 1);
        if (position is null)
        {
            position = new ProductPositionDefinition { Index = 1, Name = "产品" };
            clone.Positions.Add(position);
        }

        position.OccupiedAddress = occupiedAddressOverride.Trim();
        return clone;
    }

    private static int CheckOrder(string key) => key switch
    {
        StationHealthCheckKeys.PlcCommunication => 0,
        StationHealthCheckKeys.TriggerAddress => 1,
        StationHealthCheckKeys.Points => 2,
        StationHealthCheckKeys.AddressConflict => 3,
        StationHealthCheckKeys.Recipes => 4,
        StationHealthCheckKeys.Curves => 5,
        StationHealthCheckKeys.DataStorage => 6,
        StationHealthCheckKeys.Mes => 7,
        StationHealthCheckKeys.Basic => 8,
        StationHealthCheckKeys.Alarms => 9,
        _ => 99
    };
}
