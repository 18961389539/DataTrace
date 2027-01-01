using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Configuration;

public sealed record SavePlcConnectionCommand(
    int Id,
    string Name,
    PlcBrand Brand,
    string Host,
    int Port,
    int TimeoutMs,
    FloatWordOrder FloatWordOrder,
    bool StringHighByteFirst,
    int MergeGapWords,
    bool Enabled,
    string? Extra,
    SaveHeartbeatCommand? Heartbeat,
    string? SwitchPortRemark = null,
    string? ClockAddress = null,
    string? ClockFormat = null,
    HandshakeAckMode HandshakeAckMode = HandshakeAckMode.ResultCode)
{
    public static SavePlcConnectionCommand From(PlcConnection connection) => new(
        connection.Id,
        connection.Name,
        connection.Brand,
        connection.Host,
        connection.Port,
        connection.TimeoutMs,
        connection.FloatWordOrder,
        connection.StringHighByteFirst,
        connection.MergeGapWords,
        connection.Enabled,
        connection.Extra,
        connection.Heartbeat is null ? null : SaveHeartbeatCommand.From(connection.Heartbeat),
        connection.SwitchPortRemark,
        connection.ClockAddress,
        connection.ClockFormat,
        connection.HandshakeAckMode);

    public PlcConnection ToEntity()
    {
        var connection = new PlcConnection
        {
            Id = Id,
            Name = Name,
            Brand = Brand,
            Host = Host,
            Port = Port,
            TimeoutMs = TimeoutMs,
            FloatWordOrder = FloatWordOrder,
            StringHighByteFirst = StringHighByteFirst,
            MergeGapWords = MergeGapWords,
            Enabled = Enabled,
            Extra = Extra,
            SwitchPortRemark = string.IsNullOrWhiteSpace(SwitchPortRemark) ? null : SwitchPortRemark.Trim(),
            ClockAddress = string.IsNullOrWhiteSpace(ClockAddress) ? null : ClockAddress.Trim(),
            ClockFormat = string.IsNullOrWhiteSpace(ClockFormat) ? null : ClockFormat.Trim(),
            HandshakeAckMode = HandshakeAckMode,
            Heartbeat = Heartbeat?.ToEntity()
        };
        if (connection.Heartbeat is not null)
        {
            connection.Heartbeat.PlcConnectionId = Id;
        }

        return connection;
    }
}

public sealed record SaveHeartbeatCommand(
    int Id,
    int PlcConnectionId,
    string Address,
    int IntervalMs,
    HeartbeatMode Mode,
    bool Enabled)
{
    public static SaveHeartbeatCommand From(HeartbeatSettings heartbeat) => new(
        heartbeat.Id,
        heartbeat.PlcConnectionId,
        heartbeat.Address,
        heartbeat.IntervalMs,
        heartbeat.Mode,
        heartbeat.Enabled);

    public HeartbeatSettings ToEntity() => new()
    {
        Id = Id,
        PlcConnectionId = PlcConnectionId,
        Address = Address,
        IntervalMs = IntervalMs,
        Mode = Mode,
        Enabled = Enabled
    };
}

public sealed record SavePositionCommand(int Id, int Index, string Name, string? OccupiedAddress)
{
    public static SavePositionCommand From(ProductPositionDefinition position) => new(
        position.Id,
        position.Index,
        position.Name,
        position.OccupiedAddress);

    public ProductPositionDefinition ToEntity() => new()
    {
        Id = Id,
        Index = Index,
        Name = Name,
        OccupiedAddress = OccupiedAddress
    };
}

public sealed record SaveStationCommand(
    int Id,
    int PlcConnectionId,
    string Code,
    string Name,
    int Sequence,
    bool IsFirstStation,
    bool IsLastStation,
    string TriggerAddress,
    short TriggerValue,
    string PalletCodeAddress,
    int PalletCodeLength,
    PlcDataType PalletCodeDataType,
    int PositionCount,
    bool Enabled,
    string DataFilePath,
    DataFileFormat DataFileFormat,
    IReadOnlyList<SavePositionCommand> Positions,
    string EventIdAddress = "",
    string ConfirmationRequestAddress = "",
    string ConfirmationAckAddress = "",
    string DataFileEventField = "",
    int DataFileStabilityWindowMs = 200,
    int DataFileMaxAgeMs = 300000,
    string AcquisitionStrategyJson = "",
    string DeviceStateAddress = "",
    string DeviceStateMapJson = "",
    string HeartbeatAddress = "")
{
    public static SaveStationCommand From(Station station) => new(
        station.Id,
        station.PlcConnectionId,
        station.Code,
        station.Name,
        station.Sequence,
        station.IsFirstStation,
        station.IsLastStation,
        station.TriggerAddress,
        station.TriggerValue,
        station.PalletCodeAddress,
        station.PalletCodeLength,
        station.PalletCodeDataType,
        station.PositionCount,
        station.Enabled,
        station.DataFilePath,
        station.DataFileFormat,
        station.Positions.Select(SavePositionCommand.From).ToList(),
        station.EventIdAddress,
        station.ConfirmationRequestAddress,
        station.ConfirmationAckAddress,
        station.DataFileEventField,
        station.DataFileStabilityWindowMs,
        station.DataFileMaxAgeMs,
        station.AcquisitionStrategyJson ?? "",
        station.DeviceStateAddress ?? "",
        station.DeviceStateMapJson ?? "",
        station.HeartbeatAddress ?? "");

    public Station ToEntity() => new()
    {
        Id = Id,
        PlcConnectionId = PlcConnectionId,
        Code = Code,
        Name = Name,
        Sequence = Sequence,
        IsFirstStation = IsFirstStation,
        IsLastStation = IsLastStation,
        TriggerAddress = TriggerAddress,
        TriggerValue = TriggerValue,
        DeviceStateAddress = DeviceStateAddress,
        DeviceStateMapJson = DeviceStateMapJson,
        HeartbeatAddress = HeartbeatAddress,
        EventIdAddress = EventIdAddress,
        ConfirmationRequestAddress = ConfirmationRequestAddress,
        ConfirmationAckAddress = ConfirmationAckAddress,
        PalletCodeAddress = PalletCodeAddress,
        PalletCodeLength = PalletCodeLength,
        PalletCodeDataType = PalletCodeDataType,
        PositionCount = PositionCount,
        Enabled = Enabled,
        DataFilePath = DataFilePath,
        DataFileFormat = DataFileFormat,
        DataFileEventField = DataFileEventField,
        DataFileStabilityWindowMs = DataFileStabilityWindowMs,
        DataFileMaxAgeMs = DataFileMaxAgeMs,
        AcquisitionStrategyJson = AcquisitionStrategyJson,
        Positions = Positions.Select(x => x.ToEntity()).ToList()
    };
}
