using System.Globalization;
using System.Text;

namespace DataTrace.Export;

/// <summary>
/// CSV 导出工具：统一处理转义与 UTF-8 BOM，保证 Excel 打开中文不乱码。
/// </summary>
public static class CsvExporter
{
    /// <summary>把表头与数据行拼成 CSV 文本（不含 BOM）。</summary>
    public static string Build(IEnumerable<string> headers, IEnumerable<IEnumerable<string?>> rows)
    {
        var builder = new StringBuilder(WriteRecord(headers));
        foreach (var row in rows)
        {
            builder.Append('\n');
            builder.Append(WriteRecord(row));
        }

        return builder.ToString();
    }

    /// <summary>
    /// 带导出元数据头的 CSV：先是「元数据项,值」的 11 行上下文，空一行后再接数据表头与数据行。
    /// 元数据放在表头之前，Excel 打开即可看到这次导出的范围、筛选、排序与版本。
    /// </summary>
    public static string BuildWithMetadata(
        CsvExportMetadata metadata,
        IEnumerable<string> headers,
        IEnumerable<IEnumerable<string?>> rows)
        => BuildMetadataBlock(metadata) + Build(headers, rows);

    /// <summary>只生成元数据块（含结尾空行），供大文件导出先写元数据再逐行流式写数据。</summary>
    public static string BuildMetadataBlock(CsvExportMetadata metadata)
    {
        var builder = new StringBuilder();
        builder.Append(WriteRecord([CsvMetadataLabels.Header, CsvMetadataLabels.Value])).Append('\n');
        foreach (var (label, value) in metadata.ToRows())
        {
            builder.Append(WriteRecord([label, value])).Append('\n');
        }

        builder.Append('\n');
        return builder.ToString();
    }

    /// <summary>转义并输出单行 CSV，供大文件导出逐行写入流。</summary>
    public static string BuildRow(IEnumerable<string?> values)
        => WriteRecord(values);

    /// <summary>把 CSV 文本转成带 BOM 的 Base64，交给前端 Blob 下载。</summary>
    public static string ToBase64(string csv)
    {
        var bytes = Encoding.UTF8.GetBytes("\uFEFF" + csv);
        return Convert.ToBase64String(bytes);
    }

    /// <summary>按不变文化输出数值，避免与 CSV 分隔符冲突。</summary>
    public static string Number(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>导出文件名统一带时间戳，避免多次导出互相覆盖。</summary>
    public static string FileName(string prefix) => $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss}.csv";

    private static string WriteRecord(IEnumerable<string?> values)
    {
        // 逐行手写 RFC4180 转义：百万行级导出要遍历 120 万行，CsvHelper 每行重建配置与写入器的开销不可接受。
        // 转义口径与原 CsvHelper 配置保持一致：仅字段包含逗号、引号或换行时加引号，引号内部翻倍。
        var builder = new StringBuilder();
        var first = true;
        foreach (var value in values)
        {
            if (!first)
            {
                builder.Append(',');
            }

            first = false;
            var text = value ?? "";
            // 统一公式注入防护：=、+、@、制表符、回车及非数值负号开头的内容前置单引号。
            text = CsvFormulaGuard.Sanitize(text);
            if (text.IndexOfAny([',', '"', '\r', '\n']) >= 0)
            {
                builder.Append('"').Append(text.Replace("\"", "\"\"")).Append('"');
            }
            else
            {
                builder.Append(text);
            }
        }

        return builder.ToString();
    }
}
