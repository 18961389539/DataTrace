using System.Globalization;
using System.Text.Json;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Validation;

namespace DataTrace.Collector;

/// <summary>配置期字段的推断类型（按样例值的字面形态归类，不是采集落库类型）。</summary>
public enum FileFieldKind
{
    Number = 0,
    String = 1,
    Boolean = 2,
    Null = 3,
    Object = 4,
    Array = 5
}

/// <summary>
/// 解析出的单个字段（JSON 叶子或 CSV 一列）。
/// </summary>
/// <param name="Path">字段路径（JSON 是 <c>a.b.c</c>，CSV 是列名）。</param>
/// <param name="Sample">样例值预览（超长会截断）。</param>
/// <param name="Kind">按样例值字面形态推断的类型。</param>
/// <param name="IsNumeric">样例值能否按采集口径读成数字（含数字串；带前导零的长数字串不算，避免丢零）。</param>
/// <param name="IsEmpty">样例值为空（null 或空白）。</param>
/// <param name="Selectable">能否点「选择」当作点位字段。</param>
/// <param name="Note">诊断备注（数组不支持下标、列名重复、超层级等）。</param>
public sealed record FileFieldInfo(
    string Path,
    string Sample,
    FileFieldKind Kind,
    bool IsNumeric,
    bool IsEmpty,
    bool Selectable,
    string? Note)
{
    /// <summary>「推断类型」列的显示文本。</summary>
    public string KindText => Kind switch
    {
        FileFieldKind.Number => "数值",
        FileFieldKind.String => "文本",
        FileFieldKind.Boolean => "布尔",
        FileFieldKind.Null => "空值",
        FileFieldKind.Object => "对象",
        _ => "数组"
    };
}

/// <summary>
/// 数据文件的配置期解析结果。全程只读：不移动、不删除、不归档正式生产文件。
/// </summary>
/// <param name="FileExists">文件是否存在。</param>
/// <param name="Path">被解析的路径。</param>
/// <param name="LastWriteTime">文件最后修改时间（本地时间）。</param>
/// <param name="FileSize">实际读取的字节数。</param>
/// <param name="Encoding">识别出的编码：utf-8 / utf-8-bom / utf-16le / utf-16be / unknown。</param>
/// <param name="Ok">是否解析成功。</param>
/// <param name="Error">失败原因。</param>
/// <param name="Fields">字段清单。</param>
/// <param name="DuplicateColumns">CSV 重复列名（采集路径会拒绝这种文件）。</param>
/// <param name="Truncated">字段过多被截断（只展示前若干条）。</param>
public sealed record FileSchemaProbeResult(
    bool FileExists,
    string Path,
    DateTime? LastWriteTime,
    long FileSize,
    string Encoding,
    bool Ok,
    string? Error,
    IReadOnlyList<FileFieldInfo> Fields,
    IReadOnlyList<string> DuplicateColumns,
    bool Truncated);

/// <summary>
/// 配置期数据文件解析器：列出 JSON 字段路径 / CSV 列名、样例值与推断类型，供弹窗一键选字段。
/// </summary>
/// <remarks>
/// 与采集共用 <see cref="FileSourceContentParser"/> / <see cref="JsonFieldReader"/> / <see cref="CsvFieldReader"/>
/// 的口径，避免"配置期能选、采集却取不到"。打开文件只读共享（<see cref="FileShare.ReadWrite"/>），
/// <b>不移动、不删除、不归档</b>正式生产文件，也不写回任何内容。
/// </remarks>
public static class FileSchemaProbe
{
    /// <summary>字段行数上限，防止超大 JSON 把界面表格撑爆。</summary>
    public const int MaxFields = 300;

    /// <summary>样例值展示长度上限（字符）。</summary>
    public const int MaxSampleLength = 64;

    /// <summary>递归展开的最大层数（只为多展示一层"超限"提示，不深挖）。</summary>
    private const int MaxWalkDepth = JsonFieldRules.MaxDepth + 2;

    /// <summary>读文件并解析。文件不存在 / 过大 / 编码不识别都会返回带原因的失败结果。</summary>
    public static FileSchemaProbeResult ProbeFile(string? path, DataFileFormat format)
    {
        var target = (path ?? "").Trim();
        if (target.Length == 0)
        {
            return new FileSchemaProbeResult(
                false, "", null, 0, "unknown", false,
                "没有配置数据文件路径", [], [], false);
        }

        FileInfo info;
        try
        {
            info = new FileInfo(target);
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return new FileSchemaProbeResult(
                false, target, null, 0, "unknown", false,
                $"数据文件路径无效：{ex.Message}", [], [], false);
        }

        if (!info.Exists)
        {
            return new FileSchemaProbeResult(
                false, target, null, 0, "unknown", false,
                $"数据文件不存在：{target}", [], [], false);
        }

        byte[] bytes;
        try
        {
            // 只读 + 允许设备同时覆写/删改：解析预览绝不占用生产文件，更不归档。
            using var stream = new FileStream(
                target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > FileSourceReader.MaxInputBytes)
            {
                return new FileSchemaProbeResult(
                    true, target, info.LastWriteTime, stream.Length, "unknown", false,
                    $"数据文件超过 {FileSourceReader.MaxInputBytes / 1024 / 1024} MB 上限，请用小样例文件解析",
                    [], [], false);
            }

            using var buffer = new MemoryStream((int)stream.Length);
            stream.CopyTo(buffer);
            bytes = buffer.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new FileSchemaProbeResult(
                true, target, info.LastWriteTime, info.Length, "unknown", false,
                $"数据文件读取失败：{ex.Message}", [], [], false);
        }

        return ProbeBytes(bytes, format, target, info.LastWriteTime, bytes.LongLength);
    }

    /// <summary>解析内存里的文件内容（测试与已读到字节的场景）。</summary>
    public static FileSchemaProbeResult ProbeBytes(
        byte[] bytes,
        DataFileFormat format,
        string path = "",
        DateTime? lastWriteTime = null,
        long fileSize = -1)
    {
        var size = fileSize >= 0 ? fileSize : bytes.LongLength;
        if (bytes.Length == 0)
        {
            return new FileSchemaProbeResult(
                true, path, lastWriteTime, size, "unknown", false,
                "数据文件是空的", [], [], false);
        }

        var encoding = FileSourceContentParser.DetectEncoding(bytes);
        return format == DataFileFormat.Csv
            ? ProbeCsv(bytes, encoding, path, lastWriteTime, size)
            : ProbeJson(bytes, encoding, path, lastWriteTime, size);
    }

    private static FileSchemaProbeResult ProbeCsv(
        byte[] bytes,
        string encoding,
        string path,
        DateTime? lastWriteTime,
        long size)
    {
        // 与 FileSourceContentParser.ParseCsv 同一口径：CSV 只认 UTF-8（可带 BOM）。
        if (encoding is not ("utf-8" or "utf-8-bom"))
        {
            return new FileSchemaProbeResult(
                true, path, lastWriteTime, size, encoding, false,
                "不是 UTF-8 文本（请把 CSV 另存为 UTF-8）", [], [], false);
        }

        if (!CsvFieldReader.TryListHeaders(bytes, out var headers, out var sampleRow, out var error))
        {
            return new FileSchemaProbeResult(
                true, path, lastWriteTime, size, encoding, false,
                $"不是合法 CSV：{error}", [], [], false);
        }

        // 重复列名按采集口径会拒绝整个文件，这里只诊断不放行。
        var duplicates = headers
            .GroupBy(name => name, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();

        var fields = new List<FileFieldInfo>();
        var truncated = false;
        for (var i = 0; i < headers.Count; i++)
        {
            if (fields.Count >= MaxFields)
            {
                truncated = true;
                break;
            }

            var name = headers[i];
            var cell = i < sampleRow.Count ? sampleRow[i] : "";
            var kind = ClassifyCell(cell, out var isNumeric);
            var isEmpty = string.IsNullOrWhiteSpace(cell);
            var isDuplicate = duplicates.Contains(name, StringComparer.Ordinal);

            string? note = null;
            if (isDuplicate)
            {
                note = "表头列名重复，采集会拒绝整个文件";
            }
            else if (name.Length == 0)
            {
                note = "表头列名为空";
            }
            else if (HasLeadingZeroLoss(cell))
            {
                note = "有前导零，按数值采集会丢零（需保留请用文本类型）";
            }
            else if (isEmpty)
            {
                note = "样例值为空，无法推断类型";
            }

            var nameError = CsvColumnRules.Error(name);
            var selectable = !isDuplicate && name.Length > 0 && nameError is null;
            if (selectable is false && note is null && nameError is not null)
            {
                note = nameError;
            }

            fields.Add(new FileFieldInfo(
                name,
                Truncate(cell),
                kind,
                isNumeric,
                isEmpty,
                selectable,
                note));
        }

        return new FileSchemaProbeResult(
            true, path, lastWriteTime, size, encoding, true,
            null, fields, duplicates, truncated);
    }

    private static FileSchemaProbeResult ProbeJson(
        byte[] bytes,
        string encoding,
        string path,
        DateTime? lastWriteTime,
        long size)
    {
        if (!FileSourceContentParser.TryDecodeText(bytes, encoding, out var text))
        {
            return new FileSchemaProbeResult(
                true, path, lastWriteTime, size, encoding, false,
                "数据文件编码无法识别（仅支持 UTF-8 / UTF-16）", [], [], false);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            return new FileSchemaProbeResult(
                true, path, lastWriteTime, size, encoding, false,
                $"不是合法 JSON：{ex.Message}", [], [], false);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new FileSchemaProbeResult(
                    true, path, lastWriteTime, size, encoding, false,
                    "JSON 根节点必须是对象（数组/标量根没有可按路径取值的字段）", [], [], false);
            }

            var fields = new List<FileFieldInfo>();
            var truncated = !WalkJson(root, "", 0, fields);
            return new FileSchemaProbeResult(
                true, path, lastWriteTime, size, encoding, true,
                null, fields, [], truncated);
        }
    }

    /// <summary>递归展开 JSON。返回 false 表示字段行数已达上限（截断）。</summary>
    private static bool WalkJson(JsonElement element, string path, int depth, List<FileFieldInfo> fields)
    {
        if (fields.Count >= MaxFields)
        {
            return false;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var hasChild = false;
                foreach (var property in element.EnumerateObject())
                {
                    hasChild = true;
                    var childPath = path.Length == 0 ? property.Name : path + "." + property.Name;
                    if (!WalkJson(property.Value, childPath, depth + 1, fields))
                    {
                        return false;
                    }
                }

                if (!hasChild)
                {
                    fields.Add(new FileFieldInfo(
                        path, "{}", FileFieldKind.Object, false, false, false,
                        "空对象，取不到值"));
                }

                return true;

            case JsonValueKind.Array:
                fields.Add(new FileFieldInfo(
                    path,
                    $"[{element.GetArrayLength()} 项]",
                    FileFieldKind.Array,
                    false,
                    false,
                    false,
                    "数组不支持下标，无法选择子字段"));
                return true;

            default:
                fields.Add(MakeLeaf(path, element, depth));
                return true;
        }
    }

    private static FileFieldInfo MakeLeaf(string path, JsonElement element, int depth)
    {
        var kind = element.ValueKind switch
        {
            JsonValueKind.Number => FileFieldKind.Number,
            JsonValueKind.String => FileFieldKind.String,
            JsonValueKind.True or JsonValueKind.False => FileFieldKind.Boolean,
            _ => FileFieldKind.Null
        };

        var sample = element.ValueKind switch
        {
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.String => element.GetString() ?? "",
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => "null"
        };

        var isEmpty = kind == FileFieldKind.Null
                      || (kind == FileFieldKind.String && string.IsNullOrWhiteSpace(sample));

        // JSON 本身有类型：字符串一律按文本推断（"00123" 这类条码不能被误判成数字），
        // 但数字串仍标记 IsNumeric，供"数字与文本类型匹配"提示与手动改类型时参考。
        var isNumeric = kind == FileFieldKind.Number
                        || (kind == FileFieldKind.String && !HasLeadingZeroLoss(sample)
                            && double.TryParse(sample.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _));

        string? note;
        var overDepth = depth > JsonFieldRules.MaxDepth;
        if (overDepth)
        {
            note = $"字段路径超过 {JsonFieldRules.MaxDepth} 层上限，采集取不到";
        }
        else if (kind == FileFieldKind.Null)
        {
            note = "样例值为空，无法推断类型";
        }
        else if (isEmpty)
        {
            note = "样例值为空，无法推断类型";
        }
        else if (kind == FileFieldKind.Boolean)
        {
            note = "布尔值按文本采集（true / false）";
        }
        else if (isNumeric && kind == FileFieldKind.String)
        {
            note = "内容是数字，可按数值采集";
        }
        else if (HasLeadingZeroLoss(sample))
        {
            note = "有前导零，按数值采集会丢零（需保留请用文本类型）";
        }
        else
        {
            note = null;
        }

        return new FileFieldInfo(
            path,
            Truncate(sample),
            kind,
            isNumeric,
            isEmpty,
            Selectable: !overDepth,
            Note: note);
    }

    /// <summary>CSV 单元格类型推断：数字 → 数值，空 → 空值，其余 → 文本。</summary>
    private static FileFieldKind ClassifyCell(string cell, out bool isNumeric)
    {
        if (string.IsNullOrWhiteSpace(cell))
        {
            isNumeric = false;
            return FileFieldKind.Null;
        }

        var text = cell.Trim();
        if (HasLeadingZeroLoss(text))
        {
            isNumeric = false;
            return FileFieldKind.String;
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            isNumeric = true;
            return FileFieldKind.Number;
        }

        isNumeric = false;
        return FileFieldKind.String;
    }

    /// <summary>
    /// 像 <c>00123</c> 这样带前导零的数字串：按数值采集会静默丢零（变成 123），
    /// 条码/工号类字段尤其危险，所以推断成文本并提示。
    /// </summary>
    private static bool HasLeadingZeroLoss(string text)
    {
        var value = text.Trim();
        if (value.Length < 2)
        {
            return false;
        }

        var start = value[0] is '+' or '-' ? 1 : 0;
        return start + 1 < value.Length
               && value[start] == '0'
               && (char.IsDigit(value[start + 1]) || value[start + 1] == '.');
    }

    private static string Truncate(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        var singleLine = value.Replace("\r", "\\r").Replace("\n", "\\n");
        return singleLine.Length <= MaxSampleLength
            ? singleLine
            : singleLine[..MaxSampleLength] + "…";
    }
}
