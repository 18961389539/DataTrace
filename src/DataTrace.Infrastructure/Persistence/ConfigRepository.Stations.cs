using DataTrace.Application.Configuration;
using DataTrace.Application.Realtime;
using DataTrace.Application.Evaluation;
using DataTrace.Domain;
using DataTrace.Domain.Acquisition;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.Validation;
using DataTrace.Plc.Planning;
using DataTrace.Plc.Compatibility;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

partial class ConfigRepository
{
    public Task<IReadOnlyList<Station>> GetStationsAsync(CancellationToken cancellationToken = default)
        => ReadListAsync(
            db => db.Stations.AsNoTracking()
                .Include(x => x.PlcConnection)
                .Include(x => x.Positions)
                .Include(x => x.Tags)
                .Include(x => x.Alarms)
                .Include(x => x.Curves).ThenInclude(c => c.Series)
                .Include(x => x.Curves).ThenInclude(c => c.Criteria)
                .OrderBy(x => x.Sequence)
                .ToListAsync(cancellationToken),
            cancellationToken);

    /// <summary>
    /// 单个工站的详情读：返回未被跟踪的图，编辑表单可以改它，保存时再收成命令。
    /// </summary>
    public Task<Station?> GetStationAsync(int id, CancellationToken cancellationToken = default)
        => _db.Stations.AsNoTracking()
            .Include(x => x.Positions)
            .Include(x => x.Tags)
                .Include(x => x.Alarms)
            .Include(x => x.Curves).ThenInclude(c => c.Series)
            .Include(x => x.Curves).ThenInclude(c => c.Criteria)
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

    public async Task<int> SaveStationAsync(SaveStationCommand command, CancellationToken cancellationToken = default)
    {
        var station = command.ToEntity();
        StationWriteNormalizer.Apply(station);
        await EnsureStationInvariantsAsync(station, cancellationToken).ConfigureAwait(false);

        if (station.Id == 0)
        {
            _db.Stations.Add(station);
        }
        else
        {
            var existing = await _db.Stations
                .Include(x => x.Positions)
                .FirstOrDefaultAsync(x => x.Id == station.Id, cancellationToken)
                .ConfigureAwait(false);
            if (existing is null)
            {
                _db.Stations.Add(station);
            }
            else
            {
                _db.Entry(existing).CurrentValues.SetValues(station);
                existing.Positions.Clear();
                foreach (var p in station.Positions)
                {
                    // 命令物化出来的是新对象，但带着原来的主键。清掉再插入，避免和刚 Clear 的行抢同一个键。
                    p.Id = 0;
                    p.StationId = existing.Id;
                    existing.Positions.Add(p);
                }
            }
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await BumpVersionAsync(cancellationToken).ConfigureAwait(false);
        return station.Id;
    }

    /// <summary>
    /// 工站级的硬约束：编码唯一、握手参数可用、以及整条线的拓扑自洽。
    /// </summary>
    /// <remarks>
    /// 界面也做同样的校验，但那只是 UI：这些规则一旦被绕过（历史脏配置、脚本直接写库），
    /// 后果都落在采集端，而且表现形式很难往"配置错了"上想 ——
    /// 触发值与回写码相同会让工站被无限重复触发；一条线没有末站则托盘会话永不关闭、MES 从不上报。
    /// </remarks>
    private async Task EnsureStationInvariantsAsync(Station station, CancellationToken cancellationToken)
    {
        if (station.Code.Length == 0)
        {
            throw new InvalidOperationException("工站编码不能为空");
        }

        if (StationConfigLimits.TriggerValueError(station.TriggerValue) is { } triggerError)
        {
            throw new InvalidOperationException($"工站 {station.Code} 的{triggerError}");
        }

        var plcConnection = await _db.PlcConnections.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == station.PlcConnectionId, cancellationToken).ConfigureAwait(false);
        var plcBrand = plcConnection?.Brand ?? default;
        if (DeviceEventProtocol.ConfigurationError(station, plcBrand) is { } protocolError)
            throw new InvalidOperationException(protocolError);

        if (StationConfigLimits.PalletCodeLengthError(station.PalletCodeLength) is { } lengthError)
        {
            throw new InvalidOperationException($"工站 {station.Code} 的{lengthError}");
        }

        // 文件源点位必须有一个可读的文件：采集侧遇到"有文件源点位但路径为空"每次都失败，
        // 与其让现场对着结果码 9 排查，不如在保存工站这一步就说清楚。
        // 只校验"有文件源点位时非空"，不校验存在性：文件由设备写，配置时它完全可以还没出现。
        if (station.DataFilePath.Length == 0)
        {
            var fileSourceTag = await _db.Tags.AsNoTracking()
                .Where(x => x.StationId == station.Id && x.Source == TagDataSource.JsonFile)
                .Select(x => x.Name)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (fileSourceTag is not null)
            {
                throw new InvalidOperationException(
                    $"工站 {station.Code} 的点位 {fileSourceTag} 取自数据文件，但「数据文件路径」为空");
            }
        }

        if (station.DataFileEventField is { Length: > 256 })
        {
            throw new InvalidOperationException($"工站 {station.Code} 的文件事件标识字段过长（最多 256 字符）");
        }

        if (station.DataFileStabilityWindowMs is < 0 or > 10_000)
        {
            throw new InvalidOperationException($"工站 {station.Code} 的文件稳定窗口须在 0–10000 毫秒内");
        }

        if (station.DataFileMaxAgeMs is < 0 or > 86_400_000)
        {
            throw new InvalidOperationException($"工站 {station.Code} 的文件最大年龄须在 0–86400000 毫秒内");
        }

        if (!string.IsNullOrWhiteSpace(station.AcquisitionStrategyJson)
            && !AcquisitionStrategyConfig.TryParse(station.AcquisitionStrategyJson, out var parsedStrategy))
        {
            throw new InvalidOperationException($"工站 {station.Code} 的采集策略 JSON 格式无效，请重新选择采集策略并保存");
        }

        if (StationDeviceStateMap.Validate(station.DeviceStateMapJson) is { } mapError)
        {
            throw new InvalidOperationException($"工站 {station.Code} 的{mapError}");
        }

        if (AcquisitionStrategyConfig.TryParse(station.AcquisitionStrategyJson, out var strategy))
        {
            var strategyErrors = strategy.Validate(station);
            if (strategyErrors.Count > 0)
            {
                throw new InvalidOperationException($"工站 {station.Code} 的采集策略配置无效：{string.Join("；", strategyErrors)}");
            }

            if (strategy.Kind == AcquisitionStrategyKind.MultiDeviceJoint && strategy.LinkedDevices.Count > 0)
            {
                var linkedIds = strategy.LinkedDevices.Select(x => x.StationId).Distinct().ToList();
                var existingIds = await _db.Stations.AsNoTracking()
                    .Where(x => x.Id != station.Id && linkedIds.Contains(x.Id))
                    .Select(x => x.Id)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                var missing = linkedIds.Except(existingIds).ToList();
                if (missing.Count > 0)
                {
                    throw new InvalidOperationException(
                        $"工站 {station.Code} 的多设备联合采集引用了不存在的工站：{string.Join(", ", missing)}");
                }
            }
        }

        if (await _db.Stations.AnyAsync(
                x => x.Id != station.Id && x.Code.ToLower() == station.Code.ToLower(),
                cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"工站编码「{station.Code}」已存在");
        }

        // 与试读/采集共用同一份连接能力表校验：保存时放行、采集时才报类型/长度/字序错误的配置
        // 会让现场在停线窗口才发现问题。
        if (plcConnection is not null
            && StationAcquisitionContract.ValidateForSave(station, plcConnection, validateTrigger: false) is { Count: > 0 } contractErrors)
        {
            throw new InvalidOperationException(string.Join("；", contractErrors));
        }

        // 顺序与首末站只按"启用的工站"判定：停用的工站不参与采集，
        // 也就不该挡住维护期间的调整（例如临时停掉唯一的末站）。
        var others = await _db.Stations.AsNoTracking()
            .Where(x => x.Id != station.Id && x.Enabled)
            .Select(x => new { x.Code, x.Sequence, x.IsFirstStation, x.IsLastStation })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (!station.Enabled)
        {
            return;
        }

        if (station.Sequence <= 0)
        {
            throw new InvalidOperationException($"工站 {station.Code} 的产线顺序必须大于 0");
        }

        if (others.FirstOrDefault(x => x.Sequence == station.Sequence) is { } sameOrder)
        {
            throw new InvalidOperationException($"产线顺序 {station.Sequence} 已被工站 {sameOrder.Code} 占用");
        }

        if (station.IsFirstStation && others.FirstOrDefault(x => x.IsFirstStation) is { } first)
        {
            throw new InvalidOperationException($"工站 {first.Code} 已是首站；一条线只能有一个启用的首站");
        }

        if (station.IsLastStation && others.FirstOrDefault(x => x.IsLastStation) is { } last)
        {
            throw new InvalidOperationException($"工站 {last.Code} 已是末站；一条线只能有一个启用的末站");
        }
    }

    public async Task DeleteStationAsync(int id, CancellationToken cancellationToken = default)
    {
        var item = await _db.Stations.FindAsync([id], cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return;
        }

        // 点位随工站级联删除，它们的型号覆盖行必须一起清掉（与 DeleteTagAsync 同一套做法）：
        // 留下的悬空行在限值矩阵里看不见，却会被"覆盖点位 N 个"继续算进去。
        var tagIds = await _db.Tags.AsNoTracking()
            .Where(x => x.StationId == id)
            .Select(x => x.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (tagIds.Count > 0)
        {
            var limits = await _db.RecipeLimits
                .Where(x => tagIds.Contains(x.TagId))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            _db.RecipeLimits.RemoveRange(limits);
        }

        _db.Stations.Remove(item);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await BumpVersionAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> SaveTagAsync(SaveTagCommand command, CancellationToken cancellationToken = default)
    {
        var tag = command.ToEntity();
        tag.Name = (tag.Name ?? "").Trim();
        if (tag.Name.Length == 0)
        {
            throw new InvalidOperationException("点位名称不能为空");
        }

        var positionCount = await _db.Stations.AsNoTracking()
            .Where(x => x.Id == tag.StationId)
            .Select(x => x.PositionCount)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        tag.PositionIndex = CavityLayout.NormalizeIndex(tag.PositionIndex, positionCount);
        tag.Address = (tag.Address ?? "").Trim();
        tag.Expression = string.IsNullOrWhiteSpace(tag.Expression) ? null : tag.Expression.Trim();
        tag.ConditionExpression = string.IsNullOrWhiteSpace(tag.ConditionExpression) ? null : tag.ConditionExpression.Trim();
        tag.CalibrationJson = string.IsNullOrWhiteSpace(tag.CalibrationJson) ? null : tag.CalibrationJson!.Trim();
        tag.InvalidValues = string.IsNullOrWhiteSpace(tag.InvalidValues) ? null : tag.InvalidValues!.Trim();
        tag.RawPrecision = DecimalPrecision.Normalize(tag.RawPrecision);
        tag.StoragePrecision = DecimalPrecision.Normalize(tag.StoragePrecision);
        tag.DisplayPrecision = DecimalPrecision.Normalize(tag.DisplayPrecision);
        if (!DecimalPrecision.IsValid(command.RawPrecision) || !DecimalPrecision.IsValid(command.StoragePrecision)
            || !DecimalPrecision.IsValid(command.DisplayPrecision))
        {
            throw new InvalidOperationException($"点位 {tag.Name} 的小数精度必须在 {DecimalPrecision.MinPlaces}~{DecimalPrecision.MaxPlaces} 位之间");
        }

        if (InvalidValueRules.ValidateSpec(tag.InvalidValues) is { } invalidError)
        {
            throw new InvalidOperationException($"点位 {tag.Name} 的无效值规则非法：{invalidError}");
        }

        if (TagCalibration.ValidateJson(tag.CalibrationJson) is { } calibrationError)
        {
            throw new InvalidOperationException($"点位 {tag.Name} 的多点标定配置非法：{calibrationError}");
        }

        if (tag.Source == TagDataSource.Computed && string.IsNullOrWhiteSpace(tag.Expression))
        {
            throw new InvalidOperationException($"计算点位 {tag.Name} 必须配置数学表达式");
        }

        // 库里 (StationId, Name) 上有唯一索引，重名会抛出 SQLite 的原始错误；
        // 先查出来，用户看到的才是"哪个点位重名"（与型号/PLC 同一套做法）。
        if (await _db.Tags.AnyAsync(
                x => x.StationId == tag.StationId && x.Id != tag.Id && x.Name.ToLower() == tag.Name.ToLower(),
                cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"点位名称「{tag.Name}」在该工站下已存在");
        }

        // 对话框里也校验这一条，但那只是 UI：从 MES 或其它入口直接写库照样能留下自相矛盾的限值，
        // 而采集端只会默默把黄线收敛进红线，明细页上显示的预警限就跟实际判据不是一回事了。
        if (TagLimits.From(tag).ConsistencyError() is { } error)
        {
            throw new InvalidOperationException($"点位 {tag.Name} 的限值互相矛盾：{error}");
        }

        // 计算点位/条件采集：表达式白名单、未知引用与循环依赖必须在保存前校验。
        if (tag.Source == TagDataSource.Computed || !string.IsNullOrWhiteSpace(tag.ConditionExpression))
        {
            var siblings = await _db.Tags.AsNoTracking()
                .Where(x => x.StationId == tag.StationId && x.Id != tag.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            siblings.Add(tag);
            var plan = CalculatedTagGraph.Build(siblings);
            var ownIssue = plan.Issues.FirstOrDefault(issue =>
                issue.TagId == tag.Id || string.Equals(issue.TagName, tag.Name, StringComparison.OrdinalIgnoreCase));
            if (ownIssue is not null)
            {
                throw new InvalidOperationException($"点位 {tag.Name} 配置非法：{ownIssue.Message}");
            }
        }

        // 文件源点位没有可读的路径：这类配置在采集侧表现为"每次触发都失败（结果码 9）"，
        // 与其让现场对着结果码排查，不如在保存点位这一步就说清楚。
        // 只校验非空，不校验存在性：文件由设备写，配置时它完全可以还没出现。
        var stationContext = await _db.Stations.AsNoTracking()
            .Where(x => x.Id == tag.StationId)
            .Select(x => new { x.Code, x.DataFilePath, x.PlcConnection, x.PositionCount })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (tag.Source == TagDataSource.Computed)
        {
            if (stationContext is null)
            {
                throw new InvalidOperationException($"点位 {tag.Name} 所属的工站不存在，无法保存");
            }

            tag.Address = "";
        }
        else if (tag.Source == TagDataSource.JsonFile)
        {
            if (stationContext is null)
            {
                throw new InvalidOperationException($"点位 {tag.Name} 所属的工站不存在，无法保存");
            }

            if (string.IsNullOrWhiteSpace(stationContext.DataFilePath))
            {
                throw new InvalidOperationException(
                    $"点位 {tag.Name} 取自数据文件，但工站 {stationContext.Code} 还没配「数据文件路径」，请先到「点位」页签顶部填写或选择");
            }
        }
        else if (stationContext?.PlcConnection is { } plcConnection)
        {
            var capability = PlcConnectionCapabilityTable.For(plcConnection);
            if (!PlaceholderAddress.IsPlaceholder(tag.Address)
                && !capability.TryValidateAddress(
                    tag.Address, tag.DataType, tag.Length, tag.Scale, tag.Offset,
                    out _, out var addressError))
            {
                throw new InvalidOperationException($"点位 {tag.Name} 地址非法：{addressError}");
            }
        }

        if (tag.Id == 0)
        {
            tag.ConfigVersion = Math.Max(1, tag.ConfigVersion);
            _db.Tags.Add(tag);
        }
        else
        {
            // 不要 Update(detached)：同作用域里若已有同 Id 跟踪实例会触发 EF 冲突。
            // 与 SaveCurveAsync 一致：加载已跟踪实体再 SetValues。
            var existing = await _db.Tags.FirstOrDefaultAsync(x => x.Id == tag.Id, cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                tag.ConfigVersion = Math.Max(1, tag.ConfigVersion);
                _db.Tags.Add(tag);
            }
            else
            {
                // 配置版本由仓储统一维护：只有实质配置变化才递增，重复保存不产生空版本。
                tag.ConfigVersion = HasTagConfigChanged(existing, tag)
                    ? Math.Max(1, existing.ConfigVersion) + 1
                    : Math.Max(1, existing.ConfigVersion);
                _db.Entry(existing).CurrentValues.SetValues(tag);
            }

            // Bool/String 不能参与数值限值覆盖：改类型时清掉遗留 RecipeLimit
            if (tag.DataType is PlcDataType.Bool or PlcDataType.String)
            {
                await RemoveRecipeLimitsForTagAsync(tag.Id, cancellationToken).ConfigureAwait(false);
            }
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await BumpVersionAsync(cancellationToken).ConfigureAwait(false);
        return tag.Id;
    }

    private static bool HasTagConfigChanged(TagDefinition existing, TagDefinition next)
        => existing.StationId != next.StationId
           || !string.Equals(existing.Name, next.Name, StringComparison.Ordinal)
           || !string.Equals(existing.Address, next.Address, StringComparison.Ordinal)
           || existing.DataType != next.DataType
           || existing.Length != next.Length
           || !existing.Scale.Equals(next.Scale)
           || !existing.Offset.Equals(next.Offset)
           || !string.Equals(existing.Unit, next.Unit, StringComparison.Ordinal)
           || existing.Purpose != next.Purpose
           || !Equals(existing.LowerLimit, next.LowerLimit)
           || !Equals(existing.UpperLimit, next.UpperLimit)
           || !Equals(existing.WarningLowerLimit, next.WarningLowerLimit)
           || !Equals(existing.WarningUpperLimit, next.WarningUpperLimit)
           || !Equals(existing.TargetValue, next.TargetValue)
           || existing.EvaluationMode != next.EvaluationMode
           || !string.Equals(existing.MatchValue, next.MatchValue, StringComparison.Ordinal)
           || !string.Equals(existing.MatchSetJson, next.MatchSetJson, StringComparison.Ordinal)
           || !string.Equals(existing.StatusCodeMapJson, next.StatusCodeMapJson, StringComparison.Ordinal)
           || existing.IsRequired != next.IsRequired
           || existing.Enabled != next.Enabled
           || existing.Source != next.Source
           || !string.Equals(existing.Expression, next.Expression, StringComparison.Ordinal)
           || !string.Equals(existing.ConditionExpression, next.ConditionExpression, StringComparison.Ordinal)
           || !string.Equals(existing.CalibrationJson, next.CalibrationJson, StringComparison.Ordinal)
           || !string.Equals(existing.InvalidValues, next.InvalidValues, StringComparison.Ordinal)
           || existing.RawPrecision != next.RawPrecision
           || existing.StoragePrecision != next.StoragePrecision
           || existing.DisplayPrecision != next.DisplayPrecision
           || existing.SpcRuleMask != next.SpcRuleMask
           || !Equals(existing.ControlCenterLine, next.ControlCenterLine)
           || !Equals(existing.ControlUpperLimit, next.ControlUpperLimit)
           || !Equals(existing.ControlLowerLimit, next.ControlLowerLimit)
           || existing.ControlSampleCount != next.ControlSampleCount
           || existing.ControlCapturedAt != next.ControlCapturedAt
           || !string.Equals(existing.ControlCapturedBy, next.ControlCapturedBy, StringComparison.Ordinal);

    public async Task DeleteTagAsync(int id, CancellationToken cancellationToken = default)
    {
        var item = await _db.Tags.FindAsync([id], cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return;
        }

        // 同一事务清掉型号覆盖行，避免 TagId 悬空孤儿。
        await RemoveRecipeLimitsForTagAsync(id, cancellationToken).ConfigureAwait(false);
        _db.Tags.Remove(item);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await BumpVersionAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> SaveStationAlarmAsync(SaveStationAlarmCommand command, CancellationToken cancellationToken = default)
    {
        var alarm = command.ToEntity();
        alarm.Name = (alarm.Name ?? "").Trim();
        if (alarm.Name.Length == 0)
        {
            throw new InvalidOperationException("报警名称不能为空");
        }

        if (alarm.Name.Length > 64)
        {
            throw new InvalidOperationException("报警名称不能超过 64 个字符");
        }

        if (alarm.Remark is { Length: > 200 })
        {
            throw new InvalidOperationException("备注不能超过 200 个字符");
        }

        if (alarm.SampleIntervalMs < 500)
        {
            alarm.SampleIntervalMs = 500;
        }
        else if (alarm.SampleIntervalMs > 60000)
        {
            alarm.SampleIntervalMs = 60000;
        }

        alarm.PlcAddress = string.IsNullOrWhiteSpace(alarm.PlcAddress) ? null : alarm.PlcAddress.Trim();
        if (alarm.PlcAddress is { Length: > 64 })
        {
            throw new InvalidOperationException("PLC 报警地址不能超过 64 个字符");
        }

        if (alarm.PlcAddress is not null)
        {
            alarm.TagDefinitionId = null;
            alarm.Limit = null;
            var plcId = await _db.Stations.AsNoTracking()
                .Where(x => x.Id == alarm.StationId)
                .Select(x => (int?)x.PlcConnectionId)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (plcId is { } id)
            {
                var brand = await _db.PlcConnections.AsNoTracking()
                    .Where(x => x.Id == id)
                    .Select(x => (PlcBrand?)x.Brand)
                    .FirstOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (brand is { } plcBrand
                    && !Plc.Addresses.PlcAddressValidator.TryValidateBitOrWord(plcBrand, alarm.PlcAddress, out var parsedNew, out var addrErr))
                {
                    throw new InvalidOperationException($"报警 {alarm.Name} 的 PLC 地址无效：{addrErr}");
                }
                else if (brand is { } validBrand
                         && alarm.Enabled
                         && Plc.Addresses.PlcAddressValidator.TryValidateBitOrWord(validBrand, alarm.PlcAddress, out var parsedSelf, out _))
                {
                    var peerAlarms = await _db.StationAlarms.AsNoTracking()
                        .Where(x => x.StationId == alarm.StationId && x.Id != alarm.Id && x.Enabled && x.PlcAddress != null)
                        .Select(x => new { x.Name, x.PlcAddress })
                        .ToListAsync(cancellationToken)
                        .ConfigureAwait(false);
                    foreach (var peer in peerAlarms)
                    {
                        if (!string.IsNullOrWhiteSpace(peer.PlcAddress)
                            && Plc.Addresses.PlcAddressValidator.TryValidateBitOrWord(validBrand, peer.PlcAddress, out var parsedPeer, out _)
                            && string.Equals(parsedSelf.Area, parsedPeer.Area, StringComparison.OrdinalIgnoreCase)
                            && parsedSelf.OffsetUnit == parsedPeer.OffsetUnit
                            && parsedSelf.Offset == parsedPeer.Offset
                            && parsedSelf.IsBit == parsedPeer.IsBit
                            && (!parsedSelf.IsBit || parsedSelf.BitIndex == parsedPeer.BitIndex))
                        {
                            throw new InvalidOperationException(
                                $"报警 {alarm.Name} 的地址「{alarm.PlcAddress}」已被同工站启用报警「{peer.Name}」使用");
                        }
                    }
                }
            }
        }
        else if (alarm.TagDefinitionId is not null && alarm.Limit is null)
        {
            throw new InvalidOperationException($"报警 {alarm.Name} 已关联点位，必须填写限值");
        }

        if (alarm.TagDefinitionId is { } tagId)
        {
            var tagOk = await _db.Tags.AsNoTracking()
                .AnyAsync(x => x.Id == tagId && x.StationId == alarm.StationId, cancellationToken)
                .ConfigureAwait(false);
            if (!tagOk)
            {
                throw new InvalidOperationException($"报警 {alarm.Name} 关联的点位不属于本工站或不存在");
            }
        }

        if (await _db.StationAlarms.AnyAsync(
                x => x.StationId == alarm.StationId && x.Id != alarm.Id && x.Name.ToLower() == alarm.Name.ToLower(),
                cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"报警名称「{alarm.Name}」在该工站下已存在");
        }

        if (alarm.Id == 0)
        {
            _db.StationAlarms.Add(alarm);
        }
        else
        {
            var existing = await _db.StationAlarms.FirstOrDefaultAsync(x => x.Id == alarm.Id, cancellationToken)
                .ConfigureAwait(false);
            if (existing is null)
            {
                _db.StationAlarms.Add(alarm);
            }
            else
            {
                _db.Entry(existing).CurrentValues.SetValues(alarm);
            }
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await BumpVersionAsync(cancellationToken).ConfigureAwait(false);
        return alarm.Id;
    }

    public async Task DeleteStationAlarmAsync(int id, CancellationToken cancellationToken = default)
    {
        var item = await _db.StationAlarms.FindAsync([id], cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return;
        }

        _db.StationAlarms.Remove(item);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await BumpVersionAsync(cancellationToken).ConfigureAwait(false);
    }
}
