using System.Text;
using System.Text.Json;
using DataTrace.FileDialogs;

namespace DataTrace.Web.Tests;

public sealed class FileSampleUploadTests
{
    [Fact]
    public async Task Csv_sample_upload_returns_headers_single_row_preview_and_is_not_production_ready()
    {
        var root = Path.Combine(Path.GetTempPath(), "dt-csv-upload-" + Guid.NewGuid().ToString("N"));
        var service = new JsonUploadService(root);

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("force,temp\n12.5,40\n"));
        var result = await service.UploadAsync(new JsonUploadRequest("sample.csv", stream, "engineer"));

        Assert.True(result.Success, result.Error);
        Assert.Equal("csv", result.SourceFormat);
        Assert.Equal("utf-8", result.Encoding);
        Assert.Equal(["force", "temp"], result.Headers);
        Assert.Equal(["12.5", "40"], result.PreviewRow);
        Assert.False(result.ReadyForProduction);
        Assert.False(result.SchemaValidated);
        Assert.EndsWith(".csv", result.StoredRelativePath);
        Assert.True(File.Exists(SafeUploadPath.Resolve(root, result.StoredRelativePath!)));

        var auditLine = Assert.Single(await File.ReadAllLinesAsync(Path.Combine(root, "upload-audit.jsonl")));
        var audit = JsonSerializer.Deserialize<JsonUploadAuditRecord>(auditLine, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("csv", audit!.SourceFormat);
        Assert.Equal(["force", "temp"], audit.Headers);
        Assert.Equal(["12.5", "40"], audit.PreviewRow);
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task Csv_sample_upload_rejects_two_rows_missing_header_and_wrong_encoding()
    {
        var root = Path.Combine(Path.GetTempPath(), "dt-csv-upload-bad-" + Guid.NewGuid().ToString("N"));
        var service = new JsonUploadService(root);

        await using (var twoRows = new MemoryStream(Encoding.UTF8.GetBytes("force,temp\n12.5,40\n13,41\n")))
        {
            var result = await service.UploadAsync(new JsonUploadRequest("two.csv", twoRows, "op"));
            Assert.False(result.Success);
            Assert.Contains("只能有表头和一行数据", result.Error);
        }

        await using (var headerOnly = new MemoryStream(Encoding.UTF8.GetBytes("force,temp\n")))
        {
            var result = await service.UploadAsync(new JsonUploadRequest("header.csv", headerOnly, "op"));
            Assert.False(result.Success);
            Assert.Contains("缺少数据行", result.Error);
        }

        await using (var wrongEncoding = new MemoryStream([0x66, 0x6F, 0x72, 0x63, 0x65, 0x2C, 0x74, 0x65, 0x6D, 0x70, 0x0A, 0xB1, 0xB4, 0xB2, 0xE2, 0x2C, 0x34, 0x30, 0x0A]))
        {
            var result = await service.UploadAsync(new JsonUploadRequest("gbk.csv", wrongEncoding, "op"));
            Assert.False(result.Success);
            Assert.Contains("UTF-8", result.Error);
        }

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task Json_sample_upload_still_validates_schema_and_never_claims_production_ready()
    {
        var root = Path.Combine(Path.GetTempPath(), "dt-json-upload-" + Guid.NewGuid().ToString("N"));
        var schema = """{"type":"object","required":["name"],"properties":{"name":{"type":"string"}}}""";
        var service = new JsonUploadService(root, new JsonUploadOptions(SchemaJson: schema));

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("""{"name":"sample"}"""));
        var result = await service.UploadAsync(new JsonUploadRequest("sample.json", stream, "engineer"));

        Assert.True(result.Success);
        Assert.Equal("json", result.SourceFormat);
        Assert.True(result.SchemaValidated);
        Assert.False(result.ReadyForProduction);
        Assert.EndsWith(".json", result.StoredRelativePath);
        Directory.Delete(root, recursive: true);
    }
}
