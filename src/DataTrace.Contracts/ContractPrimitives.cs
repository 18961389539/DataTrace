using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DataTrace.Contracts;

public static class ContractVersions
{
    public const string V1 = "1.0";
    public const string Current = V1;
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface | AttributeTargets.Enum)]
public sealed class ContractVersionAttribute(string version) : Attribute
{
    public string Version { get; } = version;
}

/// <summary>对外 DTO 可实现的版本接口：同一字段只做向后兼容扩展。</summary>
public interface IVersionedContract
{
    string ContractVersion { get; }
}

/// <summary>统一响应信封：携带契约版本，避免调用方猜测字段语义。</summary>
[ContractVersion(ContractVersions.V1)]
public sealed record VersionedResponse<T>(
    string ContractVersion,
    T Data,
    string? TraceId = null,
    bool Success = true)
{
    public static VersionedResponse<T> Ok(T data, string? traceId = null)
        => new(ContractVersions.Current, data, traceId);
}

/// <summary>统一分页请求：服务端分页/排序/过滤共用。</summary>
public sealed record PageRequest(
    int Page = 1,
    int PageSize = 50,
    string? SortBy = null,
    bool SortDescending = false,
    IReadOnlyDictionary<string, string?>? Filters = null)
{
    public int SafePage => Page < 1 ? 1 : Page;
    public int SafePageSize => Math.Clamp(PageSize, 1, 500);
    public int Skip => (SafePage - 1) * SafePageSize;
}

/// <summary>统一分页结果：同时兼容页码分页与游标分页。</summary>
public sealed record PagedResult<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    long TotalCount,
    string? NextCursor = null,
    bool Truncated = false)
{
    public string ContractVersion => ContractVersions.Current;
    public int TotalPages => PageSize <= 0 ? 0 : (int)Math.Ceiling(TotalCount / (double)PageSize);
    public bool HasPrevious => Page > 1;
    public bool HasNext => NextCursor is not null || (long)Page * PageSize < TotalCount;

    public PagedResult<TNext> Map<TNext>(Func<T, TNext> selector)
        => new(Items.Select(selector).ToList(), Page, PageSize, TotalCount, NextCursor, Truncated);
}

/// <summary>统一时间格式：对外全部输出带偏移的 ISO 8601，解析时要求 Roundtrip。</summary>
public static class ContractTime
{
    public const string IsoFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffffzzz";

    public static string Format(DateTimeOffset value)
        => value.ToString(IsoFormat, CultureInfo.InvariantCulture);

    public static string Format(DateTime value)
    {
        var offset = TimeZoneInfo.Local.GetUtcOffset(value);
        return new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Unspecified), offset)
            .ToString(IsoFormat, CultureInfo.InvariantCulture);
    }

    public static DateTimeOffset Parse(string value)
        => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}

/// <summary>统一 DTO 序列化配置：camelCase、ISO 8601 时间、枚举按 camelCase 字符串输出。</summary>
public static class ContractJson
{
    public static readonly JsonSerializerOptions Default = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = false,
            PropertyNameCaseInsensitive = true
        };
        options.Converters.Add(new ContractDateTimeOffsetConverter());
        options.Converters.Add(new ContractDateTimeConverter());
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Default);
    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Default);
}

public sealed class ContractDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => ContractTime.Parse(reader.GetString() ?? "");

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
        => writer.WriteStringValue(ContractTime.Format(value));
}

public sealed class ContractDateTimeConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => ContractTime.Parse(reader.GetString() ?? "").LocalDateTime;

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
        => writer.WriteStringValue(ContractTime.Format(value));
}

/// <summary>Web 边界保护：Domain Entity 不允许直接作为对外 DTO 暴露。</summary>
public static class ContractBoundary
{
    public static bool IsDomainEntity(Type type)
    {
        var ns = type.Namespace ?? "";
        return ns.StartsWith("DataTrace.Domain", StringComparison.Ordinal);
    }

    public static void EnsureNotDomainEntity(Type type)
    {
        if (IsDomainEntity(type))
        {
            throw new InvalidOperationException($"Domain Entity 不允许直接暴露给 Web/API：{type.FullName}，请定义 DataTrace.Contracts DTO。");
        }
    }

    /// <summary>检查一个契约类型是否直接或间接引用了 Domain 命名空间或内部类型。</summary>
    public static IReadOnlyList<string> FindDomainLeaks(Type contractType)
    {
        var leaks = new List<string>();
        void Visit(Type type, string path, HashSet<Type> visited)
        {
            if (!visited.Add(type))
            {
                return;
            }
            if (IsDomainEntity(type))
            {
                leaks.Add($"{path}: {type.FullName}");
                return;
            }
            if (type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal)
                || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(Guid)
                || type == typeof(TimeSpan) || type == typeof(object))
            {
                return;
            }
            if (type.IsArray)
            {
                Visit(type.GetElementType()!, path + "[]", visited);
                return;
            }
            if (type.IsGenericType)
            {
                foreach (var arg in type.GetGenericArguments())
                {
                    Visit(arg, path + "<>", visited);
                }
            }
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.GetIndexParameters().Length > 0)
                {
                    continue;
                }
                Visit(property.PropertyType, path + "." + property.Name, visited);
            }
        }
        Visit(contractType, contractType.Name, []);
        return leaks;
    }
}

/// <summary>从契约 DTO 生成 JSON Schema（用于对外文档与向后兼容检查）。</summary>
public static class ContractSchemaGenerator
{
    public static string Generate<T>(string? id = null) => Generate(typeof(T), id);

    public static string Generate(Type type, string? id = null)
    {
        var root = BuildSchema(type, new HashSet<Type>());
        var schema = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["$id"] = id ?? type.Name,
            ["x-contract-version"] = type.GetCustomAttribute<ContractVersionAttribute>()?.Version ?? ContractVersions.Current,
            ["title"] = type.Name
        };
        if (root is JsonObject properties && properties.TryGetPropertyValue("properties", out var props))
        {
            schema["type"] = "object";
            schema["properties"] = props?.DeepClone();
            if (properties.TryGetPropertyValue("required", out var req))
            {
                schema["required"] = req?.DeepClone();
            }
            schema["additionalProperties"] = true;
        }
        else
        {
            schema["type"] = root?["type"]?.DeepClone() ?? "object";
        }

        return schema.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    public static string GenerateBundle(params Type[] types)
        => GenerateBundle((IEnumerable<Type>)types);

    public static string GenerateBundle(IEnumerable<Type> types)
    {
        var bundle = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["contractVersion"] = ContractVersions.Current
        };
        var schemas = new JsonObject();
        foreach (var type in types.Distinct())
        {
            schemas[type.Name] = JsonNode.Parse(Generate(type, type.Name));
        }
        bundle["schemas"] = schemas;
        return bundle.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static JsonObject BuildSchema(Type type, HashSet<Type> visiting)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string) || type == typeof(Guid) || type == typeof(DateTime) || type == typeof(DateTimeOffset))
        {
            return new JsonObject { ["type"] = "string" };
        }
        if (type == typeof(bool))
        {
            return new JsonObject { ["type"] = "boolean" };
        }
        if (type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte))
        {
            return new JsonObject { ["type"] = "integer" };
        }
        if (type == typeof(double) || type == typeof(float) || type == typeof(decimal))
        {
            return new JsonObject { ["type"] = "number" };
        }
        if (type.IsEnum)
        {
            return new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray(Enum.GetNames(type).Select(n => (JsonNode)JsonValue.Create(JsonNamingPolicy.CamelCase.ConvertName(n))!).ToArray())
            };
        }
        if (type.IsArray)
        {
            return new JsonObject { ["type"] = "array", ["items"] = BuildSchema(type.GetElementType()!, visiting) };
        }
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>)
            || type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>)
            || type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
        {
            return new JsonObject { ["type"] = "array", ["items"] = BuildSchema(type.GetGenericArguments()[0], visiting) };
        }
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>)
            || type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>))
        {
            return new JsonObject { ["type"] = "object", ["additionalProperties"] = BuildSchema(type.GetGenericArguments()[1], visiting) };
        }
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IDictionary<,>))
        {
            return new JsonObject { ["type"] = "object", ["additionalProperties"] = BuildSchema(type.GetGenericArguments()[1], visiting) };
        }
        if (!visiting.Add(type))
        {
            return new JsonObject { ["type"] = "object" };
        }
        try
        {
            var properties = new JsonObject();
            var required = new JsonArray();
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.GetIndexParameters().Length > 0 || property.GetCustomAttribute<JsonIgnoreAttribute>() is not null)
                {
                    continue;
                }
                var name = JsonNamingPolicy.CamelCase.ConvertName(property.Name);
                properties[name] = BuildSchema(property.PropertyType, visiting);
                if (IsRequired(property))
                {
                    required.Add(name);
                }
            }
            var result = new JsonObject { ["properties"] = properties };
            if (required.Count > 0)
            {
                result["required"] = required;
            }
            return result;
        }
        finally
        {
            visiting.Remove(type);
        }
    }

    private static bool IsRequired(PropertyInfo property)
    {
        if (property.PropertyType.IsValueType && Nullable.GetUnderlyingType(property.PropertyType) is null)
        {
            return true;
        }
        // C# required 成员在编译后带 RequiredMemberAttribute。
        return property.GetCustomAttributes().Any(a => a.GetType().Name == "RequiredMemberAttribute");
    }
}
