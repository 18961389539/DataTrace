using DataTrace.Domain;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Compatibility;

namespace DataTrace.Plc.Planning;

/// <summary>一次工站读计划的编译结果：校验错误与读计划来自同一份连接能力表。</summary>
public sealed record StationPlanCompilation(
    ReadPlan Plan,
    IReadOnlyList<AddressReadRequest> Requests,
    IReadOnlyList<string> Errors,
    PlcConnectionCapability Capability)
{
    public bool Ok => Errors.Count == 0;

    public static StationPlanCompilation Failed(PlcConnectionCapability capability, IReadOnlyList<string> errors)
        => new(
            new ReadPlan([], new Dictionary<string, IReadOnlyList<ReadSlice>>(StringComparer.OrdinalIgnoreCase)),
            [],
            errors,
            capability);
}

/// <summary>
/// 保存配置与试读/采集共用的工站契约：同一份地址、数据类型、字序、缩放、单次长度校验，
/// 以及同一份由连接能力表生成的读计划。
/// </summary>
public static class StationAcquisitionContract
{
    public static StationPlanCompilation Compile(Station station, PlcConnection connection)
        => Compile(station, connection, AddressParsers.For(connection.Brand), capabilities: null);

    public static StationPlanCompilation Compile(
        Station station,
        PlcConnection connection,
        IAddressParser parser,
        PlcCapabilities? capabilities = null)
    {
        ArgumentNullException.ThrowIfNull(station);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(parser);

        var capability = PlcConnectionCapabilityTable.For(connection, capabilities);
        var errors = new List<string>();
        var requests = BuildRequests(station, capability, parser, errors);
        return errors.Count > 0
            ? StationPlanCompilation.Failed(capability, errors)
            : new StationPlanCompilation(capability.BuildReadPlan(requests), requests, errors, capability);
    }

    /// <summary>
    /// 保存工站/点位/曲线前的统一校验：包含触发地址与所有会进入读计划的 PLC 地址。
    /// </summary>
    /// <param name="validateTrigger">
    /// 仓储保存时允许保留历史脏触发地址（例如位地址），由采集侧给出运行期告警；
    /// 发布校验与试读仍按完整能力表检查触发地址。
    /// </param>
    public static IReadOnlyList<string> ValidateForSave(
        Station station,
        PlcConnection connection,
        bool validateTrigger = true)
    {
        ArgumentNullException.ThrowIfNull(station);
        ArgumentNullException.ThrowIfNull(connection);

        var capability = PlcConnectionCapabilityTable.For(connection);
        var parser = AddressParsers.For(connection.Brand);
        var errors = new List<string>();

        if (validateTrigger)
        {
            var trigger = station.TriggerAddress?.Trim() ?? "";
            if (trigger.Length == 0)
            {
                errors.Add("触发 / 回写地址不能为空");
            }
            else if (!capability.TryValidateAddress(
                         trigger, PlcDataType.Int16, 0, 1, 0, out _, out var triggerError, parser))
            {
                errors.Add($"触发地址非法: {triggerError}");
            }
        }

        BuildRequests(station, capability, parser, errors);

        // 保存/发布校验覆盖停用的 PLC 点位与曲线：停用只是不参与采集，配置本身仍应合法，
        // 否则重新启用时才会在停线窗口发现地址/类型问题。
        foreach (var tag in station.Tags.Where(t => !t.Enabled && t.Source == TagDataSource.Plc))
        {
            if (!PlaceholderAddress.IsPlaceholder(tag.Address)
                && !capability.TryValidateAddress(
                    tag.Address, tag.DataType, tag.Length, tag.Scale, tag.Offset,
                    out _, out var tagError, parser))
            {
                errors.Add($"点位 {tag.Name} 地址非法: {tagError}");
            }
        }

        foreach (var curve in station.Curves.Where(c => !c.Enabled && c.PointCount > 0))
        {
            foreach (var series in curve.Series)
            {
                var seriesLength = series.DataType == PlcDataType.String ? 1 : 0;
                if (!capability.TryValidateAddress(
                        series.StartAddress, series.DataType, seriesLength, series.Scale, series.Offset,
                        out var seriesAddress, out var seriesError, parser))
                {
                    errors.Add($"曲线 {curve.Code} 的 {series.Role} 起始地址非法: {seriesError}");
                    continue;
                }

                var typeWords = ValueCodec.WordCountOf(series.DataType);
                var stride = Math.Max(typeWords, series.StrideWords);
                var wordCount = (curve.PointCount - 1) * stride + typeWords;
                if (!PlcAddressRanges.TryValidate(
                        capability.Brand, seriesAddress.Area, seriesAddress.Offset, wordCount,
                        seriesAddress.OffsetUnit, -1, false, out var rangeError))
                {
                    errors.Add($"曲线 {curve.Code} 的 {series.Role} 地址范围非法: {rangeError}");
                }
            }
        }

        return errors;
    }

    private static List<AddressReadRequest> BuildRequests(
        Station station,
        PlcConnectionCapability capability,
        IAddressParser parser,
        List<string> errors)
    {
        var requests = new List<AddressReadRequest>();

        if (PlaceholderAddress.IsPlaceholder(station.PalletCodeAddress))
        {
            // 占位地址保留给客户补齐，保存与读计划都不把它当成非法地址。
        }
        else if (!capability.TryValidateAddress(
                station.PalletCodeAddress,
                station.PalletCodeDataType,
                station.PalletCodeLength,
                1,
                0,
                out var palletAddress,
                out var palletError,
                parser))
        {
            errors.Add($"托盘码地址非法: {palletError}");
        }
        else
        {
            requests.Add(new AddressReadRequest
            {
                Key = "pallet",
                Address = palletAddress,
                WordCount = ValueCodec.WordCountOf(station.PalletCodeDataType, station.PalletCodeLength)
            });
        }

        if (!string.IsNullOrWhiteSpace(station.DeviceStateAddress))
        {
            if (!capability.TryValidateAddress(
                    station.DeviceStateAddress, PlcDataType.Int16, 0, 1, 0,
                    out var deviceStateAddress, out var deviceStateError, parser))
            {
                errors.Add($"设备状态地址非法: {deviceStateError}");
            }
            else
            {
                requests.Add(new AddressReadRequest
                {
                    Key = "device_state",
                    Address = deviceStateAddress,
                    WordCount = 1
                });
            }
        }

        foreach (var pos in station.Positions.Where(p => !string.IsNullOrWhiteSpace(p.OccupiedAddress)))
        {
            if (PlaceholderAddress.IsPlaceholder(pos.OccupiedAddress))
            {
                continue;
            }

            if (!capability.TryValidateAddress(
                    pos.OccupiedAddress, PlcDataType.Int16, 0, 1, 0,
                    out var occupiedAddress, out var occupiedError, parser))
            {
                errors.Add($"有料地址非法: {occupiedError}");
                continue;
            }

            requests.Add(new AddressReadRequest { Key = $"occ_{pos.Index}", Address = occupiedAddress, WordCount = 1 });
        }

        foreach (var tag in station.Tags.Where(t => t.Enabled && t.Source == TagDataSource.Plc))
        {
            if (PlaceholderAddress.IsPlaceholder(tag.Address))
            {
                continue;
            }

            if (!capability.TryValidateAddress(
                    tag.Address, tag.DataType, tag.Length, tag.Scale, tag.Offset,
                    out var tagAddress, out var tagError, parser))
            {
                errors.Add($"点位 {tag.Name} 地址非法: {tagError}");
                continue;
            }

            requests.Add(new AddressReadRequest
            {
                Key = $"tag_{tag.Id}",
                Address = tagAddress,
                WordCount = ValueCodec.WordCountOf(tag.DataType, tag.Length)
            });
        }

        foreach (var curve in station.Curves.Where(c => c.Enabled && c.PointCount > 0))
        {
            foreach (var series in curve.Series)
            {
                var seriesLength = series.DataType == PlcDataType.String ? 1 : 0;
                if (!capability.TryValidateAddress(
                        series.StartAddress, series.DataType, seriesLength, series.Scale, series.Offset,
                        out var seriesAddress, out var seriesError, parser))
                {
                    errors.Add($"曲线 {curve.Code} 的 {series.Role} 起始地址非法: {seriesError}");
                    continue;
                }

                var typeWords = ValueCodec.WordCountOf(series.DataType);
                var stride = Math.Max(typeWords, series.StrideWords);
                var wordCount = (curve.PointCount - 1) * stride + typeWords;
                if (!PlcAddressRanges.TryValidate(
                        capability.Brand, seriesAddress.Area, seriesAddress.Offset, wordCount,
                        seriesAddress.OffsetUnit, -1, false, out var rangeError))
                {
                    errors.Add($"曲线 {curve.Code} 的 {series.Role} 地址范围非法: {rangeError}");
                    continue;
                }

                requests.Add(new AddressReadRequest
                {
                    Key = $"curve_{curve.Id}_{series.Id}",
                    Address = seriesAddress,
                    WordCount = wordCount
                });
            }
        }

        return requests;
    }
}
