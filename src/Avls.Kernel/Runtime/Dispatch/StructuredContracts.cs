// ============================================================================
// 模块分层：K1 - Runtime.Dispatch（Avls.Kernel.Runtime.Dispatch）
// 文件职责：定义厂商无关的有界结构化载荷 StructuredPayload、严格校验的 StructuredSchema
//           以及可信强类型编解码适配器 IStructuredCodec<T>，用于公共能力动态调用与结果隔离。
// ============================================================================

using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Avls.Kernel.Foundation.Primitives;

namespace Avls.Kernel.Runtime.Dispatch;

/// <summary>
/// 配置结构化载荷解析与校验的物理安全上限，防止畸形或超大输入耗尽内存与栈空间。
/// </summary>
public sealed record StructuredPayloadLimits
{
    /// <summary>
    /// 获取默认结构化载荷限制实例（64 KiB、最大嵌套深度 16、对象最多 64 字段、数组最多 128 项、单字符串最长 4096 字符）。
    /// </summary>
    public static StructuredPayloadLimits Default { get; } = new();

    /// <summary>获取或初始化 UTF-8 原始 JSON 字节上限（必须严格大于 0；默认 65536）。</summary>
    public int MaxBytes { get; init; } = 65_536;

    /// <summary>获取或初始化 JSON 对象/数组最大嵌套深度（必须严格大于 0；默认 16）。</summary>
    public int MaxDepth { get; init; } = 16;

    /// <summary>获取或初始化单个 JSON 对象允许包含的最大属性数（必须严格大于 0；默认 64）。</summary>
    public int MaxPropertiesPerObject { get; init; } = 64;

    /// <summary>获取或初始化单个 JSON 数组允许包含的最大元素数（必须严格大于 0；默认 128）。</summary>
    public int MaxArrayLength { get; init; } = 128;

    /// <summary>获取或初始化单个字符串值的最大字符长度（必须严格大于 0；默认 4096）。</summary>
    public int MaxStringLength { get; init; } = 4096;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxDepth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxPropertiesPerObject);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxArrayLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxStringLength);
    }
}

/// <summary>
/// 表示经过合法性、深度与大小校验的深度不可变结构化 JSON 载荷，用于跨边界动态调用与查询返回。
/// </summary>
/// <remarks>
/// <see cref="StructuredPayload"/> 内部仅保存规范化且不可变的 JSON 文本字符串，
/// 彻底隔离外部可变对象引用；每次解析均产生独立的只读 <see cref="JsonDocument"/> 副本。
/// </remarks>
[KernelProvenImmutable]
public sealed class StructuredPayload : IEquatable<StructuredPayload>
{
    private StructuredPayload(string rawJson)
    {
        RawJson = rawJson;
    }

    /// <summary>
    /// 获取表示空 JSON 对象（<c>"{}"</c>）的共享不可变载荷实例。
    /// </summary>
    public static StructuredPayload EmptyObject { get; } = new("{}");

    /// <summary>
    /// 获取经校验的不可变 JSON 文本表示。
    /// </summary>
    public string RawJson { get; }

    /// <summary>
    /// 解析并校验 JSON 文本为有界深度不可变 <see cref="StructuredPayload"/>。
    /// </summary>
    /// <param name="json">待解析的 JSON 字符串（不允许注释或尾随逗号）。</param>
    /// <param name="limits">可选的物理安全上限；为 <see langword="null"/> 时使用 <see cref="StructuredPayloadLimits.Default"/>。</param>
    /// <returns>验证通过的 <see cref="StructuredPayload"/>。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="json"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentException">当 JSON 语法非法或超出任意物理上限时抛出。</exception>
    public static StructuredPayload FromJson(string json, StructuredPayloadLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (!TryFromJson(json, out var payload, out var error, limits))
        {
            throw new ArgumentException(error, nameof(json));
        }

        return payload!;
    }

    /// <summary>
    /// 尝试解析并校验 JSON 文本为有界不可变 <see cref="StructuredPayload"/>，失败时返回明确诊断而不抛出异常。
    /// </summary>
    /// <param name="json">待解析的 JSON 字符串。</param>
    /// <param name="payload">解析成功时输出载荷对象；失败时为 <see langword="null"/>。</param>
    /// <param name="error">解析失败时输出错误说明；成功时为空字符串。</param>
    /// <param name="limits">可选的物理安全上限。</param>
    /// <returns>解析并校验成功返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public static bool TryFromJson(
        string? json,
        out StructuredPayload? payload,
        out string error,
        StructuredPayloadLimits? limits = null)
    {
        var effectiveLimits = limits ?? StructuredPayloadLimits.Default;
        effectiveLimits.Validate();

        if (string.IsNullOrWhiteSpace(json))
        {
            payload = null;
            error = "Structured payload JSON must not be null or whitespace.";
            return false;
        }

        var byteCount = Encoding.UTF8.GetByteCount(json);
        if (byteCount > effectiveLimits.MaxBytes)
        {
            payload = null;
            error = $"Structured payload exceeds MaxBytes limit ({byteCount} > {effectiveLimits.MaxBytes}).";
            return false;
        }

        try
        {
            var docOptions = new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = effectiveLimits.MaxDepth
            };

            using var document = JsonDocument.Parse(json, docOptions);
            if (!ValidateElementBounds(document.RootElement, effectiveLimits, depth: 1, out error))
            {
                payload = null;
                return false;
            }

            payload = new StructuredPayload(document.RootElement.GetRawText());
            error = string.Empty;
            return true;
        }
        catch (JsonException ex)
        {
            payload = null;
            error = $"Invalid JSON structured payload: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 将当前载荷解析为调用方负责释放的独立 <see cref="JsonDocument"/> 视图。
    /// </summary>
    /// <returns>新分配的只读 <see cref="JsonDocument"/> 实例。</returns>
    public JsonDocument ParseDocument() =>
        JsonDocument.Parse(RawJson, new JsonDocumentOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 64
        });

    /// <inheritdoc/>
    public bool Equals(StructuredPayload? other) =>
        other is not null && string.Equals(RawJson, other.RawJson, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is StructuredPayload other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(RawJson);

    /// <inheritdoc/>
    public override string ToString() => RawJson;

    private static bool ValidateElementBounds(
        JsonElement element,
        StructuredPayloadLimits limits,
        int depth,
        out string error)
    {
        if (depth > limits.MaxDepth)
        {
            error = $"Structured payload nesting depth exceeded MaxDepth ({limits.MaxDepth}).";
            return false;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var propCount = 0;
                var seenKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var prop in element.EnumerateObject())
                {
                    propCount++;
                    if (propCount > limits.MaxPropertiesPerObject)
                    {
                        error = $"JSON object property count exceeded MaxPropertiesPerObject ({limits.MaxPropertiesPerObject}).";
                        return false;
                    }

                    if (prop.Name.Length > limits.MaxStringLength)
                    {
                        error = $"JSON property name length exceeded MaxStringLength ({limits.MaxStringLength}).";
                        return false;
                    }

                    if (!seenKeys.Add(prop.Name))
                    {
                        error = $"Duplicate JSON property '{prop.Name}' is forbidden in structured payloads.";
                        return false;
                    }

                    if (!ValidateElementBounds(prop.Value, limits, depth + 1, out error))
                    {
                        return false;
                    }
                }

                break;
            }
            case JsonValueKind.Array:
            {
                var count = 0;
                foreach (var item in element.EnumerateArray())
                {
                    count++;
                    if (count > limits.MaxArrayLength)
                    {
                        error = $"JSON array length exceeded MaxArrayLength ({limits.MaxArrayLength}).";
                        return false;
                    }

                    if (!ValidateElementBounds(item, limits, depth + 1, out error))
                    {
                        return false;
                    }
                }

                break;
            }
            case JsonValueKind.String:
            {
                var s = element.GetString() ?? string.Empty;
                if (s.Length > limits.MaxStringLength)
                {
                    error = $"JSON string length exceeded MaxStringLength ({limits.MaxStringLength}).";
                    return false;
                }

                break;
            }
        }

        error = string.Empty;
        return true;
    }
}

/// <summary>
/// 标识结构化 Schema 节点期望的 JSON 数据值类别。
/// </summary>
public enum StructuredValueKind
{
    /// <summary>JSON 对象。</summary>
    Object = 0,

    /// <summary>JSON 字符串。</summary>
    String = 1,

    /// <summary>64 位有符号整数。</summary>
    Integer = 2,

    /// <summary>有限浮点数或整数数值。</summary>
    Number = 3,

    /// <summary>布尔值。</summary>
    Boolean = 4,

    /// <summary>JSON 数组。</summary>
    Array = 5,

    /// <summary>显式空值 <c>null</c>。</summary>
    Null = 6
}

/// <summary>
/// 描述对象类型 <see cref="StructuredSchema"/> 中的单个字段约束。
/// </summary>
/// <param name="Name">字段名称（非空且不超过 64 字符）。</param>
/// <param name="Schema">字段值的递归结构化 Schema。</param>
/// <param name="Required">指示该字段在输入对象中是否为必填项。</param>
/// <param name="Description">面向发现与诊断的字段中文或通用说明文本。</param>
[KernelProvenImmutable]
public sealed record StructuredPropertySchema(
    string Name,
    StructuredSchema Schema,
    bool Required = true,
    string? Description = null);

/// <summary>
/// 表示深度不可变、厂商无关的结构化数据契约 Schema，用于在动态调用前强制执行严格参数验证。
/// </summary>
/// <remarks>
/// 本类型不仅是发现目录的说明文本，而且在每次结构化命令/查询解码前实际执行类型、必填字段、
/// 未知字段拦截、枚举白名单、数值区间、字符串/数组长度与可空策略校验。
/// </remarks>
[KernelProvenImmutable]
public sealed class StructuredSchema
{
    private const int MaxSchemaDepth = 8;
    private const int MaxSchemaProperties = 64;
    private const int MaxEnumValues = 64;
    private const int MaxDescriptionLength = 256;

    private readonly ImmutableDictionary<string, StructuredPropertySchema> _propertyLookup;

    private StructuredSchema(
        StructuredValueKind kind,
        string? description,
        bool allowNull,
        bool allowAdditionalProperties,
        ImmutableArray<StructuredPropertySchema> properties,
        StructuredSchema? itemSchema,
        ImmutableArray<string> enumValues,
        double? minimum,
        double? maximum,
        int? minLength,
        int? maxLength,
        int? minItems,
        int? maxItems)
    {
        Kind = kind;
        Description = description;
        AllowNull = allowNull;
        AllowAdditionalProperties = allowAdditionalProperties;
        Properties = properties;
        ItemSchema = itemSchema;
        EnumValues = enumValues;
        Minimum = minimum;
        Maximum = maximum;
        MinLength = minLength;
        MaxLength = maxLength;
        MinItems = minItems;
        MaxItems = maxItems;

        if (kind == StructuredValueKind.Object && properties.Length > 0)
        {
            var builder = ImmutableDictionary.CreateBuilder<string, StructuredPropertySchema>(StringComparer.Ordinal);
            for (var i = 0; i < properties.Length; i++)
            {
                var p = properties[i];
                if (string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 64)
                {
                    throw new ArgumentException($"Schema property name '{p.Name}' must be 1..64 characters.", nameof(properties));
                }

                if (p.Schema is null)
                {
                    throw new ArgumentException($"Schema property '{p.Name}' must have a non-null child schema.", nameof(properties));
                }

                if (!builder.TryAdd(p.Name, p))
                {
                    throw new ArgumentException($"Duplicate schema property '{p.Name}'.", nameof(properties));
                }
            }

            _propertyLookup = builder.ToImmutable();
        }
        else
        {
            _propertyLookup = ImmutableDictionary<string, StructuredPropertySchema>.Empty;
        }

        ValidateDefinitionDepth(depth: 1);
    }

    /// <summary>获取本 Schema 节点期望的 JSON 值类别。</summary>
    public StructuredValueKind Kind { get; }

    /// <summary>获取可选的节点说明文本。</summary>
    public string? Description { get; }

    /// <summary>获取一个值，指示该节点是否允许显式传入 JSON <c>null</c>。</summary>
    public bool AllowNull { get; }

    /// <summary>对于对象节点，指示是否允许未声明的额外字段（默认 <see langword="false"/> 严格拦截未知字段）。</summary>
    public bool AllowAdditionalProperties { get; }

    /// <summary>对于对象节点，获取按声明顺序排列的不可变属性定义集合。</summary>
    public ImmutableArray<StructuredPropertySchema> Properties { get; }

    /// <summary>对于数组节点，获取元素的子 Schema。</summary>
    public StructuredSchema? ItemSchema { get; }

    /// <summary>对于字符串节点，获取可选的允许枚举值白名单。</summary>
    public ImmutableArray<string> EnumValues { get; }

    /// <summary>对于数值/整数节点，获取允许的最小值（含）。</summary>
    public double? Minimum { get; }

    /// <summary>对于数值/整数节点，获取允许的最大值（含）。</summary>
    public double? Maximum { get; }

    /// <summary>对于字符串节点，获取最小字符长度（含）。</summary>
    public int? MinLength { get; }

    /// <summary>对于字符串节点，获取最大字符长度（含）。</summary>
    public int? MaxLength { get; }

    /// <summary>对于数组节点，获取最小元素个数（含）。</summary>
    public int? MinItems { get; }

    /// <summary>对于数组节点，获取最大元素个数（含）。</summary>
    public int? MaxItems { get; }

    /// <summary>
    /// 构造不接受额外字段的空对象 Schema（通常用于无参数命令或查询）。
    /// </summary>
    /// <param name="description">可选说明文本。</param>
    /// <returns>空对象 <see cref="StructuredSchema"/>。</returns>
    public static StructuredSchema EmptyObject(string? description = null) =>
        Object([], allowAdditionalProperties: false, description: description);

    /// <summary>
    /// 构造对象类型的结构化 Schema。
    /// </summary>
    /// <param name="properties">对象字段定义列表。</param>
    /// <param name="allowAdditionalProperties">是否允许未声明的额外属性（默认 <see langword="false"/>）。</param>
    /// <param name="allowNull">是否允许整体为 <see langword="null"/>。</param>
    /// <param name="description">可选说明文本。</param>
    /// <returns>不可变对象 <see cref="StructuredSchema"/>。</returns>
    public static StructuredSchema Object(
        IEnumerable<StructuredPropertySchema> properties,
        bool allowAdditionalProperties = false,
        bool allowNull = false,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(properties);
        var arr = properties.ToImmutableArray();
        if (arr.Length > MaxSchemaProperties)
        {
            throw new ArgumentOutOfRangeException(nameof(properties), $"Object schema exceeds {MaxSchemaProperties} properties.");
        }

        return new StructuredSchema(
            StructuredValueKind.Object,
            ValidateDescription(description),
            allowNull,
            allowAdditionalProperties,
            arr,
            itemSchema: null,
            enumValues: ImmutableArray<string>.Empty,
            minimum: null,
            maximum: null,
            minLength: null,
            maxLength: null,
            minItems: null,
            maxItems: null);
    }

    /// <summary>
    /// 构造字符串类型的结构化 Schema。
    /// </summary>
    /// <param name="minLength">可选最小长度。</param>
    /// <param name="maxLength">可选最大长度。</param>
    /// <param name="enumValues">可选允许枚举值白名单。</param>
    /// <param name="allowNull">是否允许 <c>null</c>。</param>
    /// <param name="description">可选说明文本。</param>
    /// <returns>不可变字符串 <see cref="StructuredSchema"/>。</returns>
    public static StructuredSchema String(
        int? minLength = null,
        int? maxLength = null,
        IEnumerable<string>? enumValues = null,
        bool allowNull = false,
        string? description = null)
    {
        if (minLength.HasValue && minLength.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minLength));
        }

        if (maxLength.HasValue && (maxLength.Value < 0 || (minLength.HasValue && maxLength.Value < minLength.Value)))
        {
            throw new ArgumentOutOfRangeException(nameof(maxLength));
        }

        var enums = enumValues is null ? ImmutableArray<string>.Empty : enumValues.ToImmutableArray();
        if (enums.Length > MaxEnumValues)
        {
            throw new ArgumentOutOfRangeException(nameof(enumValues), $"Enum schema exceeds {MaxEnumValues} values.");
        }

        return new StructuredSchema(
            StructuredValueKind.String,
            ValidateDescription(description),
            allowNull,
            allowAdditionalProperties: false,
            properties: ImmutableArray<StructuredPropertySchema>.Empty,
            itemSchema: null,
            enumValues: enums,
            minimum: null,
            maximum: null,
            minLength: minLength,
            maxLength: maxLength,
            minItems: null,
            maxItems: null);
    }

    /// <summary>
    /// 构造整数类型的结构化 Schema。
    /// </summary>
    /// <param name="minimum">可选最小值（含）。</param>
    /// <param name="maximum">可选最大值（含）。</param>
    /// <param name="allowNull">是否允许 <c>null</c>。</param>
    /// <param name="description">可选说明文本。</param>
    /// <returns>不可变整数 <see cref="StructuredSchema"/>。</returns>
    public static StructuredSchema Integer(
        long? minimum = null,
        long? maximum = null,
        bool allowNull = false,
        string? description = null)
    {
        if (minimum.HasValue && maximum.HasValue && maximum.Value < minimum.Value)
        {
            throw new ArgumentOutOfRangeException(nameof(maximum));
        }

        return new StructuredSchema(
            StructuredValueKind.Integer,
            ValidateDescription(description),
            allowNull,
            allowAdditionalProperties: false,
            properties: ImmutableArray<StructuredPropertySchema>.Empty,
            itemSchema: null,
            enumValues: ImmutableArray<string>.Empty,
            minimum: minimum,
            maximum: maximum,
            minLength: null,
            maxLength: null,
            minItems: null,
            maxItems: null);
    }

    /// <summary>
    /// 构造有限浮点数类型的结构化 Schema。
    /// </summary>
    /// <param name="minimum">可选最小值（含）。</param>
    /// <param name="maximum">可选最大值（含）。</param>
    /// <param name="allowNull">是否允许 <c>null</c>。</param>
    /// <param name="description">可选说明文本。</param>
    /// <returns>不可变数值 <see cref="StructuredSchema"/>。</returns>
    public static StructuredSchema Number(
        double? minimum = null,
        double? maximum = null,
        bool allowNull = false,
        string? description = null)
    {
        if (minimum.HasValue && !double.IsFinite(minimum.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(minimum));
        }

        if (maximum.HasValue && (!double.IsFinite(maximum.Value) || (minimum.HasValue && maximum.Value < minimum.Value)))
        {
            throw new ArgumentOutOfRangeException(nameof(maximum));
        }

        return new StructuredSchema(
            StructuredValueKind.Number,
            ValidateDescription(description),
            allowNull,
            allowAdditionalProperties: false,
            properties: ImmutableArray<StructuredPropertySchema>.Empty,
            itemSchema: null,
            enumValues: ImmutableArray<string>.Empty,
            minimum: minimum,
            maximum: maximum,
            minLength: null,
            maxLength: null,
            minItems: null,
            maxItems: null);
    }

    /// <summary>
    /// 构造布尔类型的结构化 Schema。
    /// </summary>
    /// <param name="allowNull">是否允许 <c>null</c>。</param>
    /// <param name="description">可选说明文本。</param>
    /// <returns>不可变布尔 <see cref="StructuredSchema"/>。</returns>
    public static StructuredSchema Boolean(bool allowNull = false, string? description = null) =>
        new(
            StructuredValueKind.Boolean,
            ValidateDescription(description),
            allowNull,
            allowAdditionalProperties: false,
            properties: ImmutableArray<StructuredPropertySchema>.Empty,
            itemSchema: null,
            enumValues: ImmutableArray<string>.Empty,
            minimum: null,
            maximum: null,
            minLength: null,
            maxLength: null,
            minItems: null,
            maxItems: null);

    /// <summary>
    /// 构造数组类型的结构化 Schema。
    /// </summary>
    /// <param name="itemSchema">数组元素的必填子 Schema。</param>
    /// <param name="minItems">可选最小元素数。</param>
    /// <param name="maxItems">可选最大元素数。</param>
    /// <param name="allowNull">是否允许 <c>null</c>。</param>
    /// <param name="description">可选说明文本。</param>
    /// <returns>不可变数组 <see cref="StructuredSchema"/>。</returns>
    public static StructuredSchema Array(
        StructuredSchema itemSchema,
        int? minItems = null,
        int? maxItems = null,
        bool allowNull = false,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(itemSchema);
        if (minItems.HasValue && minItems.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minItems));
        }

        if (maxItems.HasValue && (maxItems.Value < 0 || (minItems.HasValue && maxItems.Value < minItems.Value)))
        {
            throw new ArgumentOutOfRangeException(nameof(maxItems));
        }

        return new StructuredSchema(
            StructuredValueKind.Array,
            ValidateDescription(description),
            allowNull,
            allowAdditionalProperties: false,
            properties: ImmutableArray<StructuredPropertySchema>.Empty,
            itemSchema: itemSchema,
            enumValues: ImmutableArray<string>.Empty,
            minimum: null,
            maximum: null,
            minLength: null,
            maxLength: null,
            minItems: minItems,
            maxItems: maxItems);
    }

    /// <summary>
    /// 依据本 Schema 严格验证目标 <see cref="StructuredPayload"/>。
    /// </summary>
    /// <param name="payload">待校验的结构化载荷。</param>
    /// <param name="error">验证失败时输出具体字段与违例原因；成功时为空字符串。</param>
    /// <returns>完全满足契约返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool TryValidate(StructuredPayload? payload, out string error)
    {
        if (payload is null)
        {
            error = "Structured payload must not be null.";
            return false;
        }

        using var doc = payload.ParseDocument();
        return TryValidateElement(doc.RootElement, "$", out error);
    }

    /// <summary>
    /// 依据本 Schema 严格验证已解析的 <see cref="JsonElement"/> 节点。
    /// </summary>
    /// <param name="element">待验证的 JSON 节点。</param>
    /// <param name="path">当前诊断路径前缀。</param>
    /// <param name="error">验证失败时输出诊断信息。</param>
    /// <returns>合法返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool TryValidateElement(JsonElement element, string path, out string error)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            if (AllowNull || Kind == StructuredValueKind.Null)
            {
                error = string.Empty;
                return true;
            }

            error = $"Null value is not allowed at '{path}'.";
            return false;
        }

        switch (Kind)
        {
            case StructuredValueKind.Object:
                return ValidateObject(element, path, out error);
            case StructuredValueKind.String:
                return ValidateString(element, path, out error);
            case StructuredValueKind.Integer:
                return ValidateInteger(element, path, out error);
            case StructuredValueKind.Number:
                return ValidateNumber(element, path, out error);
            case StructuredValueKind.Boolean:
                if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    error = string.Empty;
                    return true;
                }

                error = $"Expected boolean at '{path}', got {element.ValueKind}.";
                return false;
            case StructuredValueKind.Array:
                return ValidateArray(element, path, out error);
            case StructuredValueKind.Null:
                error = $"Expected null at '{path}', got {element.ValueKind}.";
                return false;
            default:
                error = $"Unsupported schema kind '{Kind}' at '{path}'.";
                return false;
        }
    }

    /// <summary>
    /// 将当前 Schema 导出为通用 JSON Schema 文本表示，便于上层适配外部协议格式。
    /// </summary>
    /// <returns>标准 JSON Schema 字符串。</returns>
    public string ToJsonSchemaString()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteJsonSchema(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private bool ValidateObject(JsonElement element, string path, out string error)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            error = $"Expected object at '{path}', got {element.ValueKind}.";
            return false;
        }

        var presentKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in element.EnumerateObject())
        {
            presentKeys.Add(prop.Name);
            if (_propertyLookup.TryGetValue(prop.Name, out var propSchema))
            {
                if (!propSchema.Schema.TryValidateElement(prop.Value, $"{path}.{prop.Name}", out error))
                {
                    return false;
                }
            }
            else if (!AllowAdditionalProperties)
            {
                error = $"Unknown property '{prop.Name}' is forbidden at '{path}'.";
                return false;
            }
        }

        for (var i = 0; i < Properties.Length; i++)
        {
            var expected = Properties[i];
            if (expected.Required && !presentKeys.Contains(expected.Name))
            {
                error = $"Missing required property '{expected.Name}' at '{path}'.";
                return false;
            }
        }

        error = string.Empty;
        return true;
    }

    private bool ValidateString(JsonElement element, string path, out string error)
    {
        if (element.ValueKind != JsonValueKind.String)
        {
            error = $"Expected string at '{path}', got {element.ValueKind}.";
            return false;
        }

        var value = element.GetString() ?? string.Empty;
        if (MinLength.HasValue && value.Length < MinLength.Value)
        {
            error = $"String length {value.Length} at '{path}' is below MinLength ({MinLength.Value}).";
            return false;
        }

        if (MaxLength.HasValue && value.Length > MaxLength.Value)
        {
            error = $"String length {value.Length} at '{path}' exceeds MaxLength ({MaxLength.Value}).";
            return false;
        }

        if (EnumValues.Length > 0)
        {
            var matched = false;
            for (var i = 0; i < EnumValues.Length; i++)
            {
                if (string.Equals(EnumValues[i], value, StringComparison.Ordinal))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                error = $"Value '{value}' at '{path}' is not in the allowed enum set.";
                return false;
            }
        }

        error = string.Empty;
        return true;
    }

    private bool ValidateInteger(JsonElement element, string path, out string error)
    {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out var intVal))
        {
            error = $"Expected 64-bit integer at '{path}'.";
            return false;
        }

        if (Minimum.HasValue && intVal < Minimum.Value)
        {
            error = $"Integer {intVal} at '{path}' is below Minimum ({Minimum.Value.ToString(CultureInfo.InvariantCulture)}).";
            return false;
        }

        if (Maximum.HasValue && intVal > Maximum.Value)
        {
            error = $"Integer {intVal} at '{path}' exceeds Maximum ({Maximum.Value.ToString(CultureInfo.InvariantCulture)}).";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private bool ValidateNumber(JsonElement element, string path, out string error)
    {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var numVal) || !double.IsFinite(numVal))
        {
            error = $"Expected finite number at '{path}'.";
            return false;
        }

        if (Minimum.HasValue && numVal < Minimum.Value)
        {
            error = $"Number {numVal.ToString(CultureInfo.InvariantCulture)} at '{path}' is below Minimum ({Minimum.Value.ToString(CultureInfo.InvariantCulture)}).";
            return false;
        }

        if (Maximum.HasValue && numVal > Maximum.Value)
        {
            error = $"Number {numVal.ToString(CultureInfo.InvariantCulture)} at '{path}' exceeds Maximum ({Maximum.Value.ToString(CultureInfo.InvariantCulture)}).";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private bool ValidateArray(JsonElement element, string path, out string error)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            error = $"Expected array at '{path}', got {element.ValueKind}.";
            return false;
        }

        var count = 0;
        foreach (var item in element.EnumerateArray())
        {
            if (ItemSchema is not null && !ItemSchema.TryValidateElement(item, $"{path}[{count}]", out error))
            {
                return false;
            }

            count++;
        }

        if (MinItems.HasValue && count < MinItems.Value)
        {
            error = $"Array length {count} at '{path}' is below MinItems ({MinItems.Value}).";
            return false;
        }

        if (MaxItems.HasValue && count > MaxItems.Value)
        {
            error = $"Array length {count} at '{path}' exceeds MaxItems ({MaxItems.Value}).";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private void WriteJsonSchema(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        var typeName = Kind switch
        {
            StructuredValueKind.Object => "object",
            StructuredValueKind.String => "string",
            StructuredValueKind.Integer => "integer",
            StructuredValueKind.Number => "number",
            StructuredValueKind.Boolean => "boolean",
            StructuredValueKind.Array => "array",
            _ => "null"
        };
        writer.WriteString("type", typeName);

        if (!string.IsNullOrWhiteSpace(Description))
        {
            writer.WriteString("description", Description);
        }

        if (Kind == StructuredValueKind.Object)
        {
            writer.WriteBoolean("additionalProperties", AllowAdditionalProperties);
            writer.WriteStartObject("properties");
            for (var i = 0; i < Properties.Length; i++)
            {
                writer.WritePropertyName(Properties[i].Name);
                Properties[i].Schema.WriteJsonSchema(writer);
            }

            writer.WriteEndObject();

            writer.WriteStartArray("required");
            for (var i = 0; i < Properties.Length; i++)
            {
                if (Properties[i].Required)
                {
                    writer.WriteStringValue(Properties[i].Name);
                }
            }

            writer.WriteEndArray();
        }

        if (Kind == StructuredValueKind.String)
        {
            if (MinLength.HasValue)
            {
                writer.WriteNumber("minLength", MinLength.Value);
            }

            if (MaxLength.HasValue)
            {
                writer.WriteNumber("maxLength", MaxLength.Value);
            }

            if (EnumValues.Length > 0)
            {
                writer.WriteStartArray("enum");
                for (var i = 0; i < EnumValues.Length; i++)
                {
                    writer.WriteStringValue(EnumValues[i]);
                }

                writer.WriteEndArray();
            }
        }

        if (Kind is StructuredValueKind.Integer or StructuredValueKind.Number)
        {
            if (Minimum.HasValue)
            {
                writer.WriteNumber("minimum", Minimum.Value);
            }

            if (Maximum.HasValue)
            {
                writer.WriteNumber("maximum", Maximum.Value);
            }
        }

        if (Kind == StructuredValueKind.Array && ItemSchema is not null)
        {
            writer.WritePropertyName("items");
            ItemSchema.WriteJsonSchema(writer);
            if (MinItems.HasValue)
            {
                writer.WriteNumber("minItems", MinItems.Value);
            }

            if (MaxItems.HasValue)
            {
                writer.WriteNumber("maxItems", MaxItems.Value);
            }
        }

        writer.WriteEndObject();
    }

    private void ValidateDefinitionDepth(int depth)
    {
        if (depth > MaxSchemaDepth)
        {
            throw new ArgumentException($"StructuredSchema nesting depth exceeds maximum allowed ({MaxSchemaDepth}).");
        }

        if (Kind == StructuredValueKind.Object)
        {
            for (var i = 0; i < Properties.Length; i++)
            {
                Properties[i].Schema.ValidateDefinitionDepth(depth + 1);
            }
        }
        else if (Kind == StructuredValueKind.Array && ItemSchema is not null)
        {
            ItemSchema.ValidateDefinitionDepth(depth + 1);
        }
    }

    private static string? ValidateDescription(string? description)
    {
        if (description is null)
        {
            return null;
        }

        if (description.Length > MaxDescriptionLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(description),
                $"Schema description exceeds {MaxDescriptionLength} characters.");
        }

        return description;
    }
}

/// <summary>
/// 定义在可信装配期注册的结构化载荷与强类型领域参数/返回值之间的双向转换契约。
/// </summary>
/// <typeparam name="T">强类型参数或返回值类型。</typeparam>
/// <remarks>
/// 本接口仅由插件在装配期显式注册，严禁使用调用方提供的任意 CLR 类型名或反射动态激活对象。
/// </remarks>
public interface IStructuredCodec<T>
{
    /// <summary>
    /// 尝试将经 Schema 验证的 JSON 节点解码为强类型值；格式或领域值域不合法时返回 <see langword="false"/>。
    /// </summary>
    /// <param name="element">已通过结构化 Schema 检验的只读 JSON 节点。</param>
    /// <param name="value">解码成功时输出的强类型值。</param>
    /// <param name="error">解码失败时输出的错误说明。</param>
    /// <returns>解码成功返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    bool TryDecode(JsonElement element, out T value, out string error);

    /// <summary>
    /// 将隔离物化后的强类型返回值编码为有界不可变 <see cref="StructuredPayload"/>。
    /// </summary>
    /// <param name="value">已隔离的强类型值。</param>
    /// <returns>编码后的结构化载荷。</returns>
    StructuredPayload Encode(T value);
}

/// <summary>
/// 为无参数或无载荷的 <see cref="Unit"/> 类型提供内置结构化编解码器（对应空 JSON 对象 <c>"{}"</c>）。
/// </summary>
public sealed class UnitStructuredCodec : IStructuredCodec<Unit>
{
    /// <summary>获取共享单例实例。</summary>
    public static UnitStructuredCodec Instance { get; } = new();

    private UnitStructuredCodec()
    {
    }

    /// <inheritdoc/>
    public bool TryDecode(JsonElement element, out Unit value, out string error)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            value = Unit.Value;
            error = $"Expected empty JSON object for Unit, got {element.ValueKind}.";
            return false;
        }

        foreach (var prop in element.EnumerateObject())
        {
            value = Unit.Value;
            error = $"Unexpected property '{prop.Name}' for Unit payload.";
            return false;
        }

        value = Unit.Value;
        error = string.Empty;
        return true;
    }

    /// <inheritdoc/>
    public StructuredPayload Encode(Unit value) => StructuredPayload.EmptyObject;
}

/// <summary>
/// 基于委托实现的便捷结构化编解码器，便于插件在不引入反射的前提下绑定强类型载荷转换逻辑。
/// </summary>
/// <typeparam name="T">目标强类型。</typeparam>
public sealed class DelegateStructuredCodec<T> : IStructuredCodec<T>
{
    private readonly Func<JsonElement, (bool Success, T Value, string Error)> _decoder;
    private readonly Func<T, StructuredPayload> _encoder;

    /// <summary>
    /// 使用解码与编码委托构造 <see cref="DelegateStructuredCodec{T}"/>。
    /// </summary>
    /// <param name="decoder">将 JSON 元素解码为强类型值的纯函数委托。</param>
    /// <param name="encoder">将强类型值编码为结构化载荷的纯函数委托。</param>
    /// <exception cref="ArgumentNullException">当任一委托为 <see langword="null"/> 时抛出。</exception>
    public DelegateStructuredCodec(
        Func<JsonElement, (bool Success, T Value, string Error)> decoder,
        Func<T, StructuredPayload> encoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        ArgumentNullException.ThrowIfNull(encoder);
        _decoder = decoder;
        _encoder = encoder;
    }

    /// <inheritdoc/>
    public bool TryDecode(JsonElement element, out T value, out string error)
    {
        var (success, decoded, err) = _decoder(element);
        value = decoded;
        error = err ?? string.Empty;
        return success;
    }

    /// <inheritdoc/>
    public StructuredPayload Encode(T value)
    {
        var encoded = _encoder(value);
        if (encoded is null)
        {
            throw new InvalidOperationException($"Structured codec for '{typeof(T).Name}' returned null payload.");
        }

        return encoded;
    }
}
