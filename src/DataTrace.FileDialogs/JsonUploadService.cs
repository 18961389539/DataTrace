using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DataTrace.FileDialogs;

public sealed record JsonSchemaValidationResult(bool IsValid, IReadOnlyList<string> Errors)
{
    public static readonly JsonSchemaValidationResult Valid = new(true, []);
}

public static class JsonSchemaValidator
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

    /// <summary>轻量 JSON Schema 校验：支持 type/required/properties/additionalProperties/enum/items/长度与数值范围。</summary>
    public static JsonSchemaValidationResult Validate(string json, string schemaJson)
    {
        var errors = new List<string>();
        JsonDocument instance;
        JsonDocument schema;
        try
        {
            instance = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            return new JsonSchemaValidationResult(false, [$"JSON 格式非法：{ex.Message}"]);
        }
        try
        {
            schema = JsonDocument.Parse(schemaJson);
        }
        catch (JsonException ex)
        {
            instance.Dispose();
            return new JsonSchemaValidationResult(false, [$"JSON Schema 非法：{ex.Message}"]);
        }

        using (instance)
        using (schema)
        {
            ValidateNode(instance.RootElement, schema.RootElement, "$", errors);
        }
        return new JsonSchemaValidationResult(errors.Count == 0, errors);
    }

    public static JsonSchemaValidationResult ValidateFile(string path, string schemaJson)
        => Validate(File.ReadAllText(path), schemaJson);

    private static void ValidateNode(JsonElement value, JsonElement schema, string path, List<string> errors)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (schema.TryGetProperty("type", out var typeElement))
        {
            var allowed = typeElement.ValueKind == JsonValueKind.Array
                ? typeElement.EnumerateArray().Select(t => t.GetString() ?? "").ToArray()
                : [typeElement.GetString() ?? ""];
            if (!allowed.Any(t => MatchesType(value, t)))
            {
                errors.Add($"{path} 类型不匹配，期望 {string.Join("/", allowed)}，实际 {value.ValueKind}");
                return;
            }
        }

        if (schema.TryGetProperty("enum", out var enumElement) && enumElement.ValueKind == JsonValueKind.Array)
        {
            if (!enumElement.EnumerateArray().Any(e => JsonElementEquals(e, value)))
            {
                errors.Add($"{path} 不在允许的枚举值中");
            }
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
            {
                foreach (var req in required.EnumerateArray())
                {
                    var name = req.GetString() ?? "";
                    if (name.Length > 0 && !value.TryGetProperty(name, out _))
                    {
                        errors.Add($"{path}.{name} 为必填项");
                    }
                }
            }

            var properties = schema.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object
                ? props
                : default;
            var allowAdditional = !schema.TryGetProperty("additionalProperties", out var additional)
                                  || additional.ValueKind != JsonValueKind.False;
            foreach (var property in value.EnumerateObject())
            {
                if (properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty(property.Name, out var propertySchema))
                {
                    ValidateNode(property.Value, propertySchema, $"{path}.{property.Name}", errors);
                }
                else if (!allowAdditional)
                {
                    errors.Add($"{path}.{property.Name} 为不允许的额外字段");
                }
            }
            return;
        }

        if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var itemsSchema))
        {
            var i = 0;
            foreach (var item in value.EnumerateArray())
            {
                ValidateNode(item, itemsSchema, $"{path}[{i}]", errors);
                i++;
            }
            return;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            var length = value.GetString()?.Length ?? 0;
            if (schema.TryGetProperty("minLength", out var min) && min.TryGetInt32(out var minValue) && length < minValue)
            {
                errors.Add($"{path} 长度小于 {minValue}");
            }
            if (schema.TryGetProperty("maxLength", out var max) && max.TryGetInt32(out var maxValue) && length > maxValue)
            {
                errors.Add($"{path} 长度大于 {maxValue}");
            }
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
        {
            if (schema.TryGetProperty("minimum", out var minimum) && minimum.TryGetDouble(out var minValue) && number < minValue)
            {
                errors.Add($"{path} 小于最小值 {minValue}");
            }
            if (schema.TryGetProperty("maximum", out var maximum) && maximum.TryGetDouble(out var maxValue) && number > maxValue)
            {
                errors.Add($"{path} 大于最大值 {maxValue}");
            }
        }
    }

    private static bool MatchesType(JsonElement value, string type) => type switch
    {
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String,
        "number" => value.ValueKind == JsonValueKind.Number,
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => value.ValueKind == JsonValueKind.Null,
        _ => true
    };

    private static bool JsonElementEquals(JsonElement a, JsonElement b)
        => a.ValueKind == b.ValueKind && a.GetRawText() == b.GetRawText();
}

public sealed record JsonUploadOptions(
    long MaxBytes = 5 * 1024 * 1024,
    IReadOnlyCollection<string>? AllowedExtensions = null,
    string? SchemaJson = null,
    string UploadSubDirectory = "uploads/json")
{
    public IReadOnlyCollection<string> EffectiveExtensions
        => AllowedExtensions is { Count: > 0 } ? AllowedExtensions : [".json", ".csv"];
}

public sealed record JsonUploadAuditRecord(
    string UploadId,
    string UserName,
    string OriginalFileName,
    string? StoredRelativePath,
    long SizeBytes,
    string? Sha256,
    bool Success,
    bool SchemaValidated,
    string? Error,
    DateTimeOffset UploadedAtUtc,
    string? SourceFormat = null,
    string? Encoding = null,
    IReadOnlyList<string>? Headers = null,
    IReadOnlyList<string>? PreviewRow = null);

public interface IJsonUploadAuditSink
{
    Task RecordAsync(JsonUploadAuditRecord record, CancellationToken cancellationToken = default);
}

public sealed class FileJsonUploadAuditSink(string auditFilePath) : IJsonUploadAuditSink
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task RecordAsync(JsonUploadAuditRecord record, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(auditFilePath))!);
            var line = JsonSerializer.Serialize(record, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            await File.AppendAllTextAsync(auditFilePath, line + Environment.NewLine, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}

public sealed record JsonUploadRequest(
    string FileName,
    Stream Content,
    string UserName,
    string? ContentType = null);

public sealed record JsonUploadResult(
    bool Success,
    string UploadId,
    string? Error,
    string? StoredRelativePath,
    long SizeBytes,
    string? Sha256,
    bool SchemaValidated,
    IReadOnlyList<string> SchemaErrors,
    JsonUploadAuditRecord Audit,
    string? SourceFormat = null,
    string? Encoding = null,
    IReadOnlyList<string>? Headers = null,
    IReadOnlyList<string>? PreviewRow = null,
    bool ReadyForProduction = false);

/// <summary>服务端安全目录工具：阻止路径穿越、绝对路径与符号链接跳出根目录。</summary>
public static class SafeUploadPath
{
    public static string Resolve(string root, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            throw new InvalidDataException("非法相对路径");
        }
        var fullRoot = Path.GetFullPath(root);
        var candidate = Path.GetFullPath(Path.Combine(fullRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!candidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("路径越过安全目录");
        }
        return candidate;
    }
}

/// <summary>
/// 非 Windows 浏览器文件选择兜底：浏览器上传 JSON 到服务端安全目录，校验扩展名/大小/JSON Schema 并记录审计。
/// </summary>
public sealed class JsonUploadService
{
    private readonly string _safeRoot;
    private readonly JsonUploadOptions _options;
    private readonly IJsonUploadAuditSink _audit;
    private readonly TimeProvider _clock;

    public JsonUploadService(string safeRoot, JsonUploadOptions? options = null, IJsonUploadAuditSink? auditSink = null, TimeProvider? clock = null)
    {
        if (string.IsNullOrWhiteSpace(safeRoot))
        {
            throw new ArgumentException("安全目录不能为空", nameof(safeRoot));
        }
        _safeRoot = Path.GetFullPath(safeRoot);
        _options = options ?? new JsonUploadOptions();
        _audit = auditSink ?? new FileJsonUploadAuditSink(Path.Combine(_safeRoot, "upload-audit.jsonl"));
        _clock = clock ?? TimeProvider.System;
    }

    public string SafeRoot => _safeRoot;
    public JsonUploadOptions Options => _options;

    public async Task<JsonUploadResult> UploadAsync(JsonUploadRequest request, CancellationToken cancellationToken = default)
    {
        var uploadId = Guid.NewGuid().ToString("N");
        var rawName = request.FileName ?? "";
        var originalName = Path.GetFileName(rawName);
        var error = rawName.Contains('/') || rawName.Contains('\\') || rawName.Contains("..") || Path.IsPathRooted(rawName)
            ? "文件名包含非法路径字符"
            : ValidateName(originalName);
        if (error is not null)
        {
            return await FailAsync(uploadId, request.UserName, originalName, 0, error, false, [], cancellationToken)
                .ConfigureAwait(false);
        }
        var extension = Path.GetExtension(originalName).ToLowerInvariant();

        var maxBytes = _options.MaxBytes > 0 ? _options.MaxBytes : 5 * 1024 * 1024;
        byte[] content;
        try
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[64 * 1024];
            int read;
            while ((read = await request.Content.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > maxBytes)
                {
                    return await FailAsync(uploadId, request.UserName, originalName, buffer.Length + read,
                        $"文件超过大小上限 {maxBytes} 字节", false, [], cancellationToken).ConfigureAwait(false);
                }
                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            content = buffer.ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return await FailAsync(uploadId, request.UserName, originalName, 0, "读取上传内容失败", false, [], cancellationToken)
                .ConfigureAwait(false);
        }

        var schemaValidated = false;
        IReadOnlyList<string> schemaErrors = [];
        IReadOnlyList<string> headers = [];
        IReadOnlyList<string> previewRow = [];
        string detectedFormat;
        string encoding;
        if (extension == ".csv")
        {
            detectedFormat = "csv";
            if (!TryDecodeStrictUtf8(content, out _, out encoding))
            {
                return await FailAsync(uploadId, request.UserName, originalName, content.LongLength,
                    "CSV 编码错误：不是 UTF-8 文本（请把 CSV 另存为 UTF-8）", false, [], cancellationToken,
                    detectedFormat, "unknown").ConfigureAwait(false);
            }

            if (!CsvSampleParser.TryParse(content, out var preview, out var csvError))
            {
                return await FailAsync(uploadId, request.UserName, originalName, content.LongLength,
                    $"CSV 格式非法：{csvError}", false, [], cancellationToken, detectedFormat, encoding)
                    .ConfigureAwait(false);
            }

            headers = preview!.Headers;
            previewRow = preview.Row;
        }
        else
        {
            detectedFormat = "json";
            if (!TryDecodeStrictUtf8(content, out var text, out encoding))
            {
                return await FailAsync(uploadId, request.UserName, originalName, content.LongLength,
                    "JSON 编码错误：不是 UTF-8 文本", false, [], cancellationToken, detectedFormat, "unknown")
                    .ConfigureAwait(false);
            }

            try
            {
                using var _ = JsonDocument.Parse(text);
            }
            catch (JsonException ex)
            {
                return await FailAsync(uploadId, request.UserName, originalName, content.LongLength,
                    $"JSON 格式非法：{ex.Message}", false, [], cancellationToken, detectedFormat, encoding)
                    .ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(_options.SchemaJson))
            {
                schemaValidated = true;
                var validation = JsonSchemaValidator.Validate(text, _options.SchemaJson!);
                schemaErrors = validation.Errors;
                if (!validation.IsValid)
                {
                    return await FailAsync(uploadId, request.UserName, originalName, content.LongLength,
                        "JSON Schema 校验失败", schemaValidated, schemaErrors, cancellationToken,
                        detectedFormat, encoding).ConfigureAwait(false);
                }
            }
        }

        var storedRelative = $"{_options.UploadSubDirectory}/{_clock.GetUtcNow():yyyyMMddHHmmssfff}_{uploadId}{extension}";
        var storedFull = SafeUploadPath.Resolve(_safeRoot, storedRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(storedFull)!);
        var temp = storedFull + ".partial";
        await File.WriteAllBytesAsync(temp, content, cancellationToken).ConfigureAwait(false);
        File.Move(temp, storedFull, overwrite: true);
        var sha = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        var audit = new JsonUploadAuditRecord(
            uploadId, request.UserName, originalName, storedRelative, content.LongLength, sha,
            true, schemaValidated, null, _clock.GetUtcNow(), detectedFormat, encoding,
            headers.Count > 0 ? headers : null,
            previewRow.Count > 0 ? previewRow : null);
        await _audit.RecordAsync(audit, cancellationToken).ConfigureAwait(false);
        return new JsonUploadResult(true, uploadId, null, storedRelative, content.LongLength, sha,
            schemaValidated, schemaErrors, audit, detectedFormat, encoding,
            headers.Count > 0 ? headers : null,
            previewRow.Count > 0 ? previewRow : null,
            ReadyForProduction: false);
    }

    private static bool TryDecodeStrictUtf8(byte[] content, out string text, out string encoding)
    {
        var hasBom = content.Length >= 3 && content[0] == 0xEF && content[1] == 0xBB && content[2] == 0xBF;
        try
        {
            var start = hasBom ? 3 : 0;
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(content, start, content.Length - start);
            if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
            encoding = hasBom ? "utf-8-bom" : "utf-8";
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = "";
            encoding = "unknown";
            return false;
        }
    }

    private string? ValidateName(string originalName)
    {
        if (string.IsNullOrWhiteSpace(originalName) || originalName is "." or "..")
        {
            return "文件名不能为空";
        }
        if (originalName.Contains('/') || originalName.Contains('\\') || originalName.Contains(".."))
        {
            return "文件名包含非法路径字符";
        }
        var ext = Path.GetExtension(originalName).ToLowerInvariant();
        if (!_options.EffectiveExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase)))
        {
            return $"不支持的文件扩展名：{ext}（仅允许 {string.Join(",", _options.EffectiveExtensions)}）";
        }
        return null;
    }

    private async Task<JsonUploadResult> FailAsync(
        string uploadId,
        string userName,
        string originalName,
        long sizeBytes,
        string error,
        bool schemaValidated,
        IReadOnlyList<string> schemaErrors,
        CancellationToken cancellationToken,
        string? sourceFormat = null,
        string? encoding = null)
    {
        var audit = new JsonUploadAuditRecord(
            uploadId, userName, originalName, null, sizeBytes, null, false, schemaValidated, error,
            _clock.GetUtcNow(), sourceFormat, encoding);
        await _audit.RecordAsync(audit, cancellationToken).ConfigureAwait(false);
        return new JsonUploadResult(false, uploadId, error, null, sizeBytes, null, schemaValidated, schemaErrors, audit,
            sourceFormat, encoding, ReadyForProduction: false);
    }
}
