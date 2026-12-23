using System.Globalization;
using System.Text;
using System.Text.Json;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Collector;

/// <summary>文件源一次读取的状态：每个失败分支都有可区分的状态，界面与日志不靠猜。</summary>
public enum FileSourceReadStatus
{
    Ok = 0,
    Failed = 1,
    Missing = 2,
    Empty = 3,
    TooLarge = 4,
    Unstable = 5,
    Stale = 6,
    IdentityMissing = 7,
    EncodingError = 8,
    FormatError = 9,
    MissingColumn = 10,
    TypeMismatch = 11,
    ArchiveFailed = 12,
    IoError = 13
}

/// <summary>文件源内容解析结果（不含归档与跨件归属判定）。</summary>
public sealed record FileSourceParseOutcome(
    IReadOnlyDictionary<int, SourceTagValue> Values,
    FileSourceReadStatus Status,
    string Encoding,
    string? Error,
    string? EventIdentity,
    IReadOnlyList<string> Headers,
    IReadOnlyList<string> PreviewRow,
    IReadOnlyList<(string Name, string Field)> MissingFields);

/// <summary>
/// 文件源 JSON/CSV 的统一解析口径：编码识别、表头/列校验、字段类型校验与事件标识提取。
/// 试读与生产采集共用同一份实现，避免"试读能读、采集却失败"的口径漂移。
/// </summary>
public static class FileSourceContentParser
{
    public static string DetectEncoding(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return "utf-8-bom";
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return "utf-16le";
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return "utf-16be";
        }

        // 无 BOM 的 UTF-16 要先于 UTF-8 判：ASCII/数字组成的 UTF-16LE（含大量 0 字节）
        // 本身就是合法 UTF-8（NUL 是合法字节），放到 UTF-8 失败之后再嗅探会被误判成 UTF-8，
        // 解出来的是一串夹 NUL 的乱码。GBK/ANSI 没有这种 0 字节规律，仍按无法识别处理。
        if (TrySniffBomlessUtf16(bytes, out var sniffed))
        {
            return sniffed;
        }

        try
        {
            _ = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
            return "utf-8";
        }
        catch (DecoderFallbackException)
        {
            return "unknown";
        }
    }

    /// <summary>按 0 字节在奇偶位上的分布识别无 BOM 的 UTF-16（判定条件与历史一致，只是提前到这里跑）。</summary>
    private static bool TrySniffBomlessUtf16(byte[] bytes, out string encoding)
    {
        encoding = "";
        if (bytes.Length < 4 || bytes.Length % 2 != 0)
        {
            return false;
        }

        var zeroEven = 0;
        var zeroOdd = 0;
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == 0)
            {
                if (i % 2 == 0) zeroEven++;
                else zeroOdd++;
            }
        }

        if (zeroOdd > bytes.Length / 4 && zeroEven < bytes.Length / 16)
        {
            encoding = "utf-16le";
            return true;
        }

        if (zeroEven > bytes.Length / 4 && zeroOdd < bytes.Length / 16)
        {
            encoding = "utf-16be";
            return true;
        }

        return false;
    }

    public static bool TryDecodeText(byte[] bytes, string encoding, out string text)
    {
        text = "";
        try
        {
            if (encoding is "utf-8" or "utf-8-bom")
            {
                var start = encoding == "utf-8-bom" && bytes.Length >= 3 ? 3 : 0;
                text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                    .GetString(bytes, start, bytes.Length - start);
                if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
                return true;
            }

            if (encoding is "utf-16le" or "utf-16be")
            {
                // 只有真的带着 BOM 才跳头两个字节：无 BOM 的 UTF-16（靠 0 字节嗅探出来的）
                // 盲目跳 2 字节会把第一个字符丢掉（JSON 开头的 { 直接没了）。
                var hasBom = bytes.Length >= 2
                    && (encoding == "utf-16le"
                        ? bytes[0] == 0xFF && bytes[1] == 0xFE
                        : bytes[0] == 0xFE && bytes[1] == 0xFF);
                var start = hasBom ? 2 : 0;
                text = new UnicodeEncoding(encoding == "utf-16be", byteOrderMark: false, throwOnInvalidBytes: true)
                    .GetString(bytes, start, bytes.Length - start);
                if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
                return true;
            }
        }
        catch (DecoderFallbackException)
        {
        }
        catch (ArgumentException)
        {
        }

        return false;
    }

    public static FileSourceParseOutcome Parse(Station station, byte[] bytes)
    {
        var encoding = DetectEncoding(bytes);
        var fileTags = station.Tags
            .Where(tag => tag.Enabled && tag.Source == TagDataSource.JsonFile)
            .ToList();
        var identityField = (station.DataFileEventField ?? "").Trim();

        if (station.DataFileFormat == DataFileFormat.Csv)
        {
            return ParseCsv(fileTags, identityField, bytes, encoding);
        }

        return ParseJson(fileTags, identityField, bytes, encoding);
    }

    private static FileSourceParseOutcome ParseCsv(
        IReadOnlyList<TagDefinition> fileTags,
        string identityField,
        byte[] bytes,
        string encoding)
    {
        if (encoding is not ("utf-8" or "utf-8-bom"))
        {
            return Failure(encoding, FileSourceReadStatus.EncodingError,
                "不是 UTF-8 文本（请把 CSV 另存为 UTF-8）");
        }

        if (!CsvFieldReader.TryParse(bytes, out var row, out var headers, out var error))
        {
            var status = error?.Contains("UTF-8", StringComparison.Ordinal) == true
                         || error?.Contains("文本", StringComparison.Ordinal) == true
                ? FileSourceReadStatus.EncodingError
                : FileSourceReadStatus.FormatError;
            return Failure(encoding, status, $"不是合法 CSV：{error}");
        }

        var expectedColumns = fileTags
            .Select(tag => (tag.Name, Field: (tag.Address ?? "").Trim()))
            .Where(item => item.Field.Length > 0)
            .ToList();
        var missingColumns = expectedColumns
            .Where(item => !headers.Contains(item.Field, StringComparer.Ordinal) || !row.ContainsKey(item.Field))
            .Select(item => item.Field)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (missingColumns.Count > 0)
        {
            return new FileSourceParseOutcome(
                new Dictionary<int, SourceTagValue>(),
                FileSourceReadStatus.MissingColumn,
                encoding,
                $"数据文件缺少列：{string.Join("、", missingColumns)}（表头：{string.Join(",", headers)}）",
                null,
                headers,
                [],
                []);
        }

        if (identityField.Length > 0)
        {
            if (!headers.Contains(identityField, StringComparer.Ordinal)
                || !row.TryGetValue(identityField, out var identity)
                || string.IsNullOrWhiteSpace(identity))
            {
                return new FileSourceParseOutcome(
                    new Dictionary<int, SourceTagValue>(),
                    FileSourceReadStatus.IdentityMissing,
                    encoding,
                    $"数据文件缺少事件标识列「{identityField}」或值为空，无法证明属于当前产品，请人工核对",
                    null,
                    headers,
                    [],
                    []);
            }
        }

        var values = new Dictionary<int, SourceTagValue>();
        foreach (var tag in fileTags)
        {
            var column = (tag.Address ?? "").Trim();
            if (column.Length == 0 || !row.TryGetValue(column, out var cell))
            {
                continue;
            }

            if (tag.DataType == PlcDataType.String)
            {
                values[tag.Id] = new SourceTagValue(Numeric: null, Text: cell);
                continue;
            }

            if (string.IsNullOrWhiteSpace(cell))
            {
                continue;
            }

            if (!double.TryParse(cell.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var numeric))
            {
                return new FileSourceParseOutcome(
                    values,
                    FileSourceReadStatus.TypeMismatch,
                    encoding,
                    $"列「{column}」的值「{cell}」不是数字（可能带单位）",
                    identityField.Length > 0 ? row[identityField] : null,
                    headers,
                    [],
                    []);
            }

            values[tag.Id] = new SourceTagValue(Numeric: numeric, Text: null);
        }

        var preview = headers.Select(header => row.TryGetValue(header, out var value) ? value : "").ToList();
        return new FileSourceParseOutcome(
            values,
            FileSourceReadStatus.Ok,
            encoding,
            null,
            identityField.Length > 0 ? row[identityField] : null,
            headers,
            preview,
            []);
    }

    private static FileSourceParseOutcome ParseJson(
        IReadOnlyList<TagDefinition> fileTags,
        string identityField,
        byte[] bytes,
        string encoding)
    {
        if (!TryDecodeText(bytes, encoding, out var text))
        {
            return Failure(encoding, FileSourceReadStatus.EncodingError,
                "数据文件编码无法识别（仅支持 UTF-8 / UTF-16）");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            return Failure(encoding, FileSourceReadStatus.FormatError, $"不是合法 JSON：{ex.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            if (JsonFieldReader.TryFindDuplicateProperty(root, out var duplicatePointer, out var duplicateName))
            {
                return Failure(
                    encoding,
                    FileSourceReadStatus.FormatError,
                    $"JSON 存在重复属性名「{duplicateName}」（{duplicatePointer}），无法确定唯一取值，请修正数据文件");
            }

            string? eventIdentity = null;
            if (identityField.Length > 0)
            {
                if (!JsonFieldReader.TryResolve(root, identityField, out var identityElement)
                    || identityElement.ValueKind == JsonValueKind.Null)
                {
                    return new FileSourceParseOutcome(
                        new Dictionary<int, SourceTagValue>(),
                        FileSourceReadStatus.IdentityMissing,
                        encoding,
                        $"数据文件缺少事件标识字段「{identityField}」，无法证明属于当前产品，请人工核对",
                        null,
                        [],
                        [],
                        []);
                }

                if (!JsonFieldReader.TryReadText(root, identityField, out eventIdentity)
                    || string.IsNullOrWhiteSpace(eventIdentity))
                {
                    return new FileSourceParseOutcome(
                        new Dictionary<int, SourceTagValue>(),
                        FileSourceReadStatus.IdentityMissing,
                        encoding,
                        $"数据文件事件标识字段「{identityField}」为空或类型不支持，无法证明属于当前产品，请人工核对",
                        null,
                        [],
                        [],
                        []);
                }
            }

            var values = new Dictionary<int, SourceTagValue>();
            var missing = new List<(string Name, string Field)>();
            foreach (var tag in fileTags)
            {
                var field = (tag.Address ?? "").Trim();
                if (field.Length == 0 || !JsonFieldReader.TryResolve(root, field, out var element))
                {
                    missing.Add((tag.Name, field));
                    continue;
                }

                if (element.ValueKind == JsonValueKind.Null)
                {
                    missing.Add((tag.Name, field));
                    continue;
                }

                if (tag.DataType == PlcDataType.String)
                {
                    if (!JsonFieldReader.TryReadText(root, field, out var textValue))
                    {
                        return new FileSourceParseOutcome(
                            values,
                            FileSourceReadStatus.TypeMismatch,
                            encoding,
                            $"字段「{field}」不是文本/数字，类型不匹配",
                            eventIdentity,
                            [],
                            [],
                            []);
                    }

                    values[tag.Id] = new SourceTagValue(Numeric: null, Text: textValue);
                }
                else if (JsonFieldReader.TryReadNumeric(root, field, out var numeric))
                {
                    values[tag.Id] = new SourceTagValue(Numeric: numeric, Text: null);
                }
                else
                {
                    return new FileSourceParseOutcome(
                        values,
                        FileSourceReadStatus.TypeMismatch,
                        encoding,
                        $"字段「{field}」不是数字（可能带单位或类型不匹配）",
                        eventIdentity,
                        [],
                        [],
                        []);
                }
            }

            return new FileSourceParseOutcome(
                values,
                FileSourceReadStatus.Ok,
                encoding,
                null,
                eventIdentity,
                [],
                [],
                missing);
        }
    }

    private static FileSourceParseOutcome Failure(string encoding, FileSourceReadStatus status, string error)
        => new(
            new Dictionary<int, SourceTagValue>(),
            status,
            encoding,
            error,
            null,
            [],
            [],
            []);
}
