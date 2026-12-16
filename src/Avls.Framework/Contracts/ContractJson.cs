// ============================================================================
// 模块分层：Framework - Contracts（Avls.Framework）
// 文件职责：限定出站 JSON 的字节和结构规模，按同一规则写入匿名参数、已知 DTO 与结果。
// ============================================================================

using System.Buffers;
using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avls.Kernel.Foundation.Primitives;

namespace Avls.Framework;

/// <summary>将可信调用方提供的对象写入一次性 UTF-8 缓冲。线上输入不能选择 CLR 类型。</summary>
internal static class ContractJson
{
    // 对计量单位分别设限。即使临时结构由插件提供，进入内核前也只能有一个有界字节值。
    internal const int MaxBytes = 65_536;
    internal const int MaxDepth = 16;
    internal const int MaxProperties = 64;
    internal const int MaxElements = 128;
    internal const int MaxLength = 4096;
    internal static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // 无参动作使用空对象；成功的空返回值使用 JSON null，二者绝不混淆。
    internal static EncodedValue EncodeArguments(object? args) =>
        args switch
        {
            null => EncodedValue.CopyFrom("{}"u8),
            JsonArguments raw => EncodeJson(raw.Text),
            JsonElement element => EncodeJson(element.GetRawText()),
            _ => Encode(args)
        };

    // 仅接收经过提供方输出验证的字节。分离数据生命周期，避免泄漏文档和事务上下文。
    internal static JsonElement ReadResult(EncodedValue bytes)
    {
        using var document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = MaxDepth });
        return document.RootElement.Clone();
    }

    internal static EncodedValue EncodeJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (json.Length > MaxBytes || StrictUtf8.GetByteCount(json) > MaxBytes)
        {
            throw new JsonException("JSON 超过最大字节数。");
        }
        return EncodedValue.CopyFrom(StrictUtf8.GetBytes(json));
    }

    // 根据编译期注解确定线上名称。禁止空字段和保留的类型元数据前缀。
    internal static string Name(PropertyInfo property)
    {
        string name = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ??
            JsonNamingPolicy.CamelCase.ConvertName(property.Name);
        if (string.IsNullOrWhiteSpace(name) || name.StartsWith('$') || name.Length > 128)
        {
            throw new InvalidOperationException("DTO 属性名称无效。");
        }
        return name;
    }

    internal static EncodedValue Encode(object? value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = MaxDepth });
        Write(writer, value, 0);
        writer.Flush();
        if (buffer.WrittenCount > MaxBytes) throw new JsonException("编码结果过大。");
        return EncodedValue.CopyFrom(buffer.WrittenSpan);
    }

    private static void Write(Utf8JsonWriter writer, object? value, int depth)
    {
        // 1. 先检查已写字节，再限制每次追加的最大对象、数组与字符串，避免构造无界中间字符串。
        if (depth > MaxDepth || writer.BytesCommitted + writer.BytesPending > MaxBytes)
        {
            throw new JsonException("JSON 超过协议边界。");
        }

        switch (value)
        {
            case null or VoidResult: writer.WriteNullValue(); return;
            case JsonElement element:
                // 保留嵌套原始 JSON 的重复键和数值词法，随后仍由完整契约复核深度和字段。
                var raw = element.GetRawText();
                if (raw.Length > MaxBytes) throw new JsonException("JSON 超过最大字节数。");
                writer.WriteRawValue(raw);
                return;
            case bool b: writer.WriteBooleanValue(b); return;
            case int i: writer.WriteNumberValue(i); return;
            case long l: writer.WriteNumberValue(l); return;
            case float f when float.IsFinite(f): writer.WriteNumberValue(f); return;
            case double d when double.IsFinite(d): writer.WriteNumberValue(d); return;
            case float or double: throw new JsonException("非有限数无效。");
            case string s:
                if (s.Length > 2 * MaxLength || s.EnumerateRunes().Count() > MaxLength)
                    throw new JsonException("字符串过长。");
                _ = StrictUtf8.GetByteCount(s);
                writer.WriteStringValue(s);
                return;
            case Enum enumeration:
                writer.WriteStringValue(Enum.GetName(enumeration.GetType(), enumeration) ??
                    throw new JsonException("枚举值未声明。"));
                return;
            case IList list when IsCollection(list.GetType()):
                if (list.Count > MaxElements) throw new JsonException("数组过长。");
                writer.WriteStartArray();
                foreach (var item in list) Write(writer, item, depth + 1);
                writer.WriteEndArray();
                return;
        }

        // 2. 不委托给对象提供的 JsonConverter，也不调用类型激活器。任意字典和其他容器不作为对象展开。
        var type = value.GetType();
        if (value is IEnumerable or Delegate || type.Assembly == typeof(object).Assembly ||
            type.Assembly == typeof(EncodedValue).Assembly || type.Assembly == typeof(ContractJson).Assembly ||
            type.GetCustomAttribute<JsonConverterAttribute>() is not null)
        {
            throw new JsonException("无法编码不受支持的对象。");
        }

        var properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public);
        if (properties.Length > MaxProperties) throw new JsonException("对象字段过多。");
        writer.WriteStartObject();
        foreach (var property in properties)
        {
            if (property.GetIndexParameters().Length != 0 || property.GetMethod?.IsPublic != true ||
                property.GetCustomAttribute<JsonConverterAttribute>() is not null)
                throw new JsonException("属性无法作为契约字段。");
            writer.WritePropertyName(Name(property));
            Write(writer, property.GetValue(value), depth + 1);
        }
        writer.WriteEndObject();
    }

    internal static bool IsCollection(Type type) =>
        type.IsSZArray || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>));
}
