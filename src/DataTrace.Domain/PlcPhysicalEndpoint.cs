using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Domain;

/// <summary>
/// 物理 PLC 端点。同一品牌、主机和端口视为同一台设备，逻辑连接应共用一条 TCP/驱动连接。
/// 模拟器按连接 Id 隔离，避免演示和测试里多台模拟 PLC 互相抢同一份内存映像。
/// </summary>
public static class PlcPhysicalEndpoint
{
    public static string Key(PlcConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.Brand == PlcBrand.Simulator)
        {
            return $"simulator:{connection.Id}";
        }

        var host = (connection.Host ?? "").Trim().ToLowerInvariant();
        return $"{connection.Brand}|{host}|{connection.Port}";
    }

    public static bool SharesPhysicalDevice(PlcConnection left, PlcConnection right)
        => string.Equals(Key(left), Key(right), StringComparison.Ordinal);

    public static IReadOnlyList<PlcConnection> GroupMembers(
        IEnumerable<PlcConnection> connections,
        PlcConnection connection)
    {
        var key = Key(connection);
        return connections
            .Where(item => item.Enabled && string.Equals(Key(item), key, StringComparison.Ordinal))
            .OrderBy(item => item.Id)
            .ToList();
    }

    public static int PrimaryId(IEnumerable<PlcConnection> connections, PlcConnection connection)
    {
        var members = GroupMembers(connections, connection);
        return members.Count == 0 ? connection.Id : members[0].Id;
    }

    public static bool IsPrimary(IEnumerable<PlcConnection> connections, PlcConnection connection)
        => PrimaryId(connections, connection) == connection.Id;

    public static IReadOnlyList<int> SharedIds(IEnumerable<PlcConnection> connections, int plcConnectionId)
    {
        var list = connections as IReadOnlyList<PlcConnection> ?? connections.ToList();
        var current = list.FirstOrDefault(item => item.Id == plcConnectionId);
        if (current is null)
        {
            return [plcConnectionId];
        }

        return GroupMembers(list, current).Select(item => item.Id).ToList();
    }
}
