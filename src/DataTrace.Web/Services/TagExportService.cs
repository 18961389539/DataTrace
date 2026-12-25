using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Web.Services;

/// <summary>
/// 点位表导出服务：生成标准 Excel (.xlsx) 或 UTF-8 BOM CSV，
/// 表头与格式与 <see cref="TagImportService"/> 完全双向兼容，导出后可直接编辑并重新导入。
/// </summary>
public static class TagExportService
{
    private static readonly string[] Headers =
    [
        "点位名称",
        "数据来源",
        "PLC 地址",
        "数据类型",
        "长度",
        "倍率",
        "偏移",
        "单位",
        "字段用途",
        "判定模式",
        "规格下限",
        "规格上限",
        "预警下限",
        "预警上限",
        "目标值",
        "必填",
        "启用",
        "数学表达式",
        "条件采集",
        "多点标定",
        "无效值规则",
        "原始精度",
        "存储精度",
        "显示精度"
    ];

    public static byte[] ExportCsv(IEnumerable<TagDefinition> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", Headers.Select(EscapeCsv)));
        foreach (var tag in tags.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
        {
            var row = BuildRow(tag);
            sb.AppendLine(string.Join(",", row.Select(EscapeCsv)));
        }

        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        return utf8Bom.GetBytes(sb.ToString());
    }

    public static byte[] ExportXlsx(IEnumerable<TagDefinition> tags, string sheetName = "点位表")
    {
        ArgumentNullException.ThrowIfNull(tags);
        var safeSheetName = SanitizeSheetName(sheetName);

        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteXmlEntry(archive, "[Content_Types].xml", BuildContentTypesXml());
            WriteXmlEntry(archive, "_rels/.rels", BuildRootRelsXml());
            WriteXmlEntry(archive, "xl/workbook.xml", BuildWorkbookXml(safeSheetName));
            WriteXmlEntry(archive, "xl/_rels/workbook.xml.rels", BuildWorkbookRelsXml());
            WriteXmlEntry(archive, "xl/worksheets/sheet1.xml", BuildWorksheetXml(tags));
        }

        return ms.ToArray();
    }

    private static string[] BuildRow(TagDefinition tag) =>
    [
        tag.Name ?? "",
        FormatSource(tag.Source),
        tag.Source == TagDataSource.Computed ? "" : (tag.Address ?? ""),
        tag.DataType.ToString(),
        tag.Length.ToString(CultureInfo.InvariantCulture),
        tag.Scale.ToString("G15", CultureInfo.InvariantCulture),
        tag.Offset.ToString("G15", CultureInfo.InvariantCulture),
        tag.Unit ?? "",
        FormatPurpose(tag.Purpose),
        tag.EvaluationMode.ToString(),
        FormatNullableDouble(tag.LowerLimit),
        FormatNullableDouble(tag.UpperLimit),
        FormatNullableDouble(tag.WarningLowerLimit),
        FormatNullableDouble(tag.WarningUpperLimit),
        FormatNullableDouble(tag.TargetValue),
        tag.IsRequired ? "是" : "否",
        tag.Enabled ? "是" : "否",
        tag.Expression ?? "",
        tag.ConditionExpression ?? "",
        tag.CalibrationJson ?? "",
        tag.InvalidValues ?? "",
        tag.RawPrecision?.ToString(CultureInfo.InvariantCulture) ?? "",
        tag.StoragePrecision?.ToString(CultureInfo.InvariantCulture) ?? "",
        tag.DisplayPrecision?.ToString(CultureInfo.InvariantCulture) ?? ""
    ];

    private static string FormatSource(TagDataSource source) => source switch
    {
        TagDataSource.JsonFile => "文件",
        TagDataSource.Computed => "计算",
        _ => "PLC"
    };

    private static string FormatPurpose(TagPurpose purpose) => purpose switch
    {
        TagPurpose.DiscreteResult => "离散结果",
        TagPurpose.Identity => "身份追溯",
        TagPurpose.Diagnostic => "诊断状态",
        _ => "质量测量"
    };

    private static string FormatNullableDouble(double? value)
        => value.HasValue ? value.Value.ToString("G15", CultureInfo.InvariantCulture) : "";

    private static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        if (value.Contains(',') || value.Contains('"') || value.Contains('\r') || value.Contains('\n'))
        {
            return $"\"{value.Replace("\"", "\"\"")}\"";
        }

        return value;
    }

    private static string SanitizeSheetName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "点位表";
        }

        var invalid = new[] { '\\', '/', '?', '*', '[', ']', ':' };
        var cleaned = new string(name.Where(c => !invalid.Contains(c)).ToArray()).Trim();
        if (cleaned.Length == 0)
        {
            return "点位表";
        }

        return cleaned.Length > 31 ? cleaned[..31] : cleaned;
    }

    private static void WriteXmlEntry(ZipArchive archive, string path, XDocument doc)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        doc.Save(writer, SaveOptions.DisableFormatting);
    }

    private static XDocument BuildContentTypesXml()
    {
        XNamespace ns = "http://schemas.openxmlformats.org/package/2006/content-types";
        return new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(ns + "Types",
                new XElement(ns + "Default",
                    new XAttribute("Extension", "rels"),
                    new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
                new XElement(ns + "Default",
                    new XAttribute("Extension", "xml"),
                    new XAttribute("ContentType", "application/xml")),
                new XElement(ns + "Override",
                    new XAttribute("PartName", "/xl/workbook.xml"),
                    new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml")),
                new XElement(ns + "Override",
                    new XAttribute("PartName", "/xl/worksheets/sheet1.xml"),
                    new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"))));
    }

    private static XDocument BuildRootRelsXml()
    {
        XNamespace ns = "http://schemas.openxmlformats.org/package/2006/relationships";
        return new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(ns + "Relationships",
                new XElement(ns + "Relationship",
                    new XAttribute("Id", "rId1"),
                    new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument"),
                    new XAttribute("Target", "xl/workbook.xml"))));
    }

    private static XDocument BuildWorkbookXml(string sheetName)
    {
        XNamespace main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        return new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(main + "workbook",
                new XAttribute(XNamespace.Xmlns + "r", r),
                new XElement(main + "sheets",
                    new XElement(main + "sheet",
                        new XAttribute("name", sheetName),
                        new XAttribute("sheetId", "1"),
                        new XAttribute(r + "id", "rId1")))));
    }

    private static XDocument BuildWorkbookRelsXml()
    {
        XNamespace ns = "http://schemas.openxmlformats.org/package/2006/relationships";
        return new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(ns + "Relationships",
                new XElement(ns + "Relationship",
                    new XAttribute("Id", "rId1"),
                    new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet"),
                    new XAttribute("Target", "worksheets/sheet1.xml"))));
    }

    private static XDocument BuildWorksheetXml(IEnumerable<TagDefinition> tags)
    {
        XNamespace main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var sheetData = new XElement(main + "sheetData");

        var rowNumber = 1;
        sheetData.Add(BuildXmlRow(main, rowNumber++, Headers));
        foreach (var tag in tags.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
        {
            sheetData.Add(BuildXmlRow(main, rowNumber++, BuildRow(tag)));
        }

        return new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(main + "worksheet", sheetData));
    }

    private static XElement BuildXmlRow(XNamespace main, int rowNumber, IReadOnlyList<string> values)
    {
        var row = new XElement(main + "row", new XAttribute("r", rowNumber));
        for (var col = 0; col < values.Count; col++)
        {
            var cellRef = $"{ColumnName(col + 1)}{rowNumber}";
            var value = values[col] ?? "";
            var tElement = new XElement(main + "t", value);
            if (value.Length > 0 && (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1])))
            {
                tElement.SetAttributeValue(XNamespace.Xml + "space", "preserve");
            }

            row.Add(new XElement(main + "c",
                new XAttribute("r", cellRef),
                new XAttribute("t", "inlineStr"),
                new XElement(main + "is", tElement)));
        }

        return row;
    }

    private static string ColumnName(int oneBasedColumn)
    {
        var sb = new StringBuilder();
        var n = oneBasedColumn;
        while (n > 0)
        {
            n--;
            sb.Insert(0, (char)('A' + (n % 26)));
            n /= 26;
        }

        return sb.ToString();
    }
}
