using System.Text;
using DataTrace.Domain.Entities;
using DataTrace.Plc.Addresses;

namespace DataTrace.Web.Services;

public enum PlcAddressMapChangeKind
{
    Added = 0,
    Removed = 1,
    Moved = 2,
    TypeChanged = 3
}

public sealed record PlcAddressMapChange(
    PlcAddressMapChangeKind Kind,
    string OwnerLabel,
    string Category,
    string? StationCode,
    string BeforeText,
    string AfterText)
{
    public string KindText => Kind switch
    {
        PlcAddressMapChangeKind.Added => "新增",
        PlcAddressMapChangeKind.Removed => "移除",
        PlcAddressMapChangeKind.Moved => "地址变化",
        _ => "类型变化"
    };
}

/// <summary>修改前后地址变化对比：按使用对象（点位/曲线/固定地址/保留区）比较地址范围与类型。</summary>
public static class PlcAddressMemoryMapComparer
{
    public static IReadOnlyList<PlcAddressMapChange> Compare(
        IReadOnlyList<PlcAddressMemoryMapRow> before,
        IReadOnlyList<PlcAddressMemoryMapRow> after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var beforeMap = Index(before);
        var afterMap = Index(after);
        var changes = new List<PlcAddressMapChange>();

        foreach (var (key, rows) in beforeMap)
        {
            if (!afterMap.TryGetValue(key, out var nextRows))
            {
                foreach (var oldRow in rows)
                {
                    changes.Add(Change(oldRow, null, PlcAddressMapChangeKind.Removed));
                }

                continue;
            }

            foreach (var oldRow in rows)
            {
                if (nextRows.Count == 0)
                {
                    changes.Add(Change(oldRow, null, PlcAddressMapChangeKind.Removed));
                    continue;
                }

                var newRow = nextRows.Dequeue();
                if (oldRow.Area != newRow.Area || oldRow.StartOffset != newRow.StartOffset)
                {
                    changes.Add(Change(oldRow, newRow, PlcAddressMapChangeKind.Moved));
                }
                else if (!string.Equals(oldRow.TypeText, newRow.TypeText, StringComparison.Ordinal))
                {
                    // 同一基址换数据类型（如 Int16→Int32 会同时改变占用宽度）按类型变化报告。
                    changes.Add(Change(oldRow, newRow, PlcAddressMapChangeKind.TypeChanged));
                }
                else if (oldRow.EndOffset != newRow.EndOffset || oldRow.OffsetUnit != newRow.OffsetUnit)
                {
                    changes.Add(Change(oldRow, newRow, PlcAddressMapChangeKind.Moved));
                }
            }
        }

        foreach (var (_, rows) in afterMap)
        {
            foreach (var newRow in rows)
            {
                changes.Add(Change(null, newRow, PlcAddressMapChangeKind.Added));
            }
        }

        return changes
            .OrderBy(change => change.Kind)
            .ThenBy(change => change.OwnerLabel, StringComparer.OrdinalIgnoreCase)
            .ThenBy(change => change.AfterText, StringComparer.Ordinal)
            .ToList();
    }

    private static Dictionary<string, Queue<PlcAddressMemoryMapRow>> Index(IReadOnlyList<PlcAddressMemoryMapRow> rows)
    {
        var map = new Dictionary<string, Queue<PlcAddressMemoryMapRow>>(StringComparer.Ordinal);
        foreach (var row in rows.Where(row => !row.IsFree))
        {
            if (!map.TryGetValue(row.OwnerKey, out var queue))
            {
                queue = new Queue<PlcAddressMemoryMapRow>();
                map[row.OwnerKey] = queue;
            }

            queue.Enqueue(row);
        }

        return map;
    }

    private static PlcAddressMapChange Change(
        PlcAddressMemoryMapRow? before,
        PlcAddressMemoryMapRow? after,
        PlcAddressMapChangeKind kind)
    {
        var sample = after ?? before!;
        return new PlcAddressMapChange(
            kind,
            sample.OwnerLabel,
            sample.Category,
            sample.StationCode,
            before is null ? "—" : Describe(before),
            after is null ? "—" : Describe(after));
    }

    private static string Describe(PlcAddressMemoryMapRow row)
        => string.IsNullOrWhiteSpace(row.TypeText) || row.TypeText == "—"
            ? row.RangeText
            : $"{row.RangeText} · {row.TypeText}";
}

/// <summary>导出给 PLC 工程师的地址分配表（CSV，带 UTF-8 BOM，含空闲区间与重叠状态）。</summary>
public static class PlcAddressMapCsv
{
    public const string Header = "地址范围,使用对象,所属工站,类型,存储区域,访问,状态,备注";

    public static string Build(PlcAddressMemoryMap map, IEnumerable<PlcAddressMemoryMapRow>? rows = null)
    {
        ArgumentNullException.ThrowIfNull(map);
        var builder = new StringBuilder();
        builder.Append('\uFEFF').AppendLine(Header);
        foreach (var row in rows ?? map.Rows)
        {
            var fields = new[]
            {
                row.RangeText,
                row.OwnerLabel,
                row.StationCode ?? "",
                row.TypeText,
                row.AreaDisplayName,
                row.AccessText,
                row.StatusText,
                row.IsFree ? "未配置地址不能直接认定为 PLC 实际空闲，需与 PLC 程序核对" : ""
            };
            builder.AppendLine(string.Join(",", fields.Select(Escape)));
        }

        return builder.ToString();
    }

    public static string FileName(PlcConnection connection, DateTime? now = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var unsafeChars = Path.GetInvalidFileNameChars();
        var name = new string((connection.Name ?? "").Select(ch => unsafeChars.Contains(ch) ? '_' : ch).ToArray()).Trim();
        if (name.Length == 0)
        {
            name = $"PLC{connection.Id}";
        }

        return $"PLC地址分配表_{name}_{(now ?? DateTime.Now):yyyyMMdd_HHmmss}.csv";
    }

    private static string Escape(string value)
    {
        if (value.IndexOfAny([',', '"', '\r', '\n']) < 0)
        {
            return value;
        }

        return $"\"{value.Replace("\"", "\"\"")}\"";
    }
}
