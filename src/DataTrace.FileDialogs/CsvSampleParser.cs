using System.Text;

namespace DataTrace.FileDialogs;

/// <summary>CSV 样本预览：表头列名 + 唯一一行数据（与生产采集口径一致）。</summary>
public sealed record CsvSamplePreview(IReadOnlyList<string> Headers, IReadOnlyList<string> Row);

/// <summary>
/// 浏览器上传样本用的 CSV 解析：只认 UTF-8（可带 BOM）、逗号分隔、第一行表头、恰好一行数据。
/// 与采集侧 CsvFieldReader 保持同样的结构约束，避免"上传成功、采集却失败"。
/// </summary>
public static class CsvSampleParser
{
    public static bool TryParse(byte[] bytes, out CsvSamplePreview? preview, out string? error)
    {
        preview = null;
        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            error = "不是 UTF-8 文本（请把 CSV 另存为 UTF-8）";
            return false;
        }

        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        if (!TryParseRecords(text, out var records, out error))
        {
            return false;
        }

        var rows = records.Where(record => record.Any(cell => cell.Length > 0)).ToList();
        if (rows.Count == 0)
        {
            error = "没有表头";
            return false;
        }

        var header = rows[0].Select(cell => cell.Trim()).ToList();
        if (header.Any(name => name.Length == 0))
        {
            error = "表头有空列名";
            return false;
        }

        if (header.Distinct(StringComparer.Ordinal).Count() != header.Count)
        {
            error = "表头列名重复";
            return false;
        }

        if (rows.Count == 1)
        {
            error = "CSV 缺少数据行（须有表头和一行数据）";
            return false;
        }

        if (rows.Count > 2)
        {
            error = $"只能有表头和一行数据，当前有 {rows.Count - 1} 行";
            return false;
        }

        var data = rows[1];
        var row = new List<string>(header.Count);
        for (var i = 0; i < header.Count; i++)
        {
            row.Add(i < data.Count ? data[i] : "");
        }

        preview = new CsvSamplePreview(header, row);
        error = null;
        return true;
    }

    private static bool TryParseRecords(string text, out List<List<string>> records, out string? error)
    {
        records = [];
        error = null;
        var current = new List<string>();
        var cell = new StringBuilder();
        var inQuotes = false;
        var fieldStarted = false;
        var i = 0;
        while (i < text.Length)
        {
            var ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        cell.Append('"');
                        i += 2;
                        continue;
                    }

                    inQuotes = false;
                    i++;
                    continue;
                }

                cell.Append(ch);
                i++;
                continue;
            }

            if (ch == '"' && cell.Length == 0 && !fieldStarted)
            {
                inQuotes = true;
                fieldStarted = true;
                i++;
                continue;
            }

            if (ch == ',')
            {
                current.Add(cell.ToString());
                cell.Clear();
                fieldStarted = false;
                i++;
                continue;
            }

            if (ch == '\r' || ch == '\n')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                current.Add(cell.ToString());
                cell.Clear();
                fieldStarted = false;
                records.Add(current);
                current = [];
                i++;
                continue;
            }

            cell.Append(ch);
            fieldStarted = true;
            i++;
        }

        if (inQuotes)
        {
            error = "CSV 格式无效：引号未闭合";
            return false;
        }

        if (cell.Length > 0 || current.Count > 0 || fieldStarted)
        {
            current.Add(cell.ToString());
            records.Add(current);
        }

        return true;
    }
}
