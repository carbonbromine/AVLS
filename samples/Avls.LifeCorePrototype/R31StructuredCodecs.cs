// ============================================================================
// 模块分层：Sample - R3.1 领域结构化载荷编解码辅助（Avls.LifeCorePrototype）
// 文件职责：提供无反射、确定性、面向公共能力导出与只读查询的通用结构化 Schema 与
//           IStructuredCodec<T> 构造辅助工具，供 LifeCore 原型与 Case A/B/C 场景复用。
// ============================================================================

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avls.Kernel.Runtime.Dispatch;

namespace Avls.LifeCorePrototype;

/// <summary>
/// 提供显式字段映射的 <see cref="IStructuredCodec{T}"/> 与通用 <see cref="StructuredSchema"/> 辅助构造器。
/// </summary>
public static class R31StructuredCodecs
{
    /// <summary>
    /// 获取封装单个 <c>value</c> 字符串属性的结构化 Schema。
    /// </summary>
    public static StructuredSchema SingleStringSchema { get; } = StructuredSchema.Object(
        [new StructuredPropertySchema("value", StructuredSchema.String(minLength: 1, maxLength: 256, description: "字符串参数"), Required: true)],
        description: "单字符串对象载荷");

    /// <summary>
    /// 获取封装单个 <c>value</c> 有限数值属性的结构化 Schema。
    /// </summary>
    public static StructuredSchema SingleNumberSchema { get; } = StructuredSchema.Object(
        [new StructuredPropertySchema("value", StructuredSchema.Number(description: "有限数值参数"), Required: true)],
        description: "单数值对象载荷");

    /// <summary>
    /// 获取允许任意已校验 JSON 对象的开放结构化 Schema（供内部跨所有者强类型事务桥接导出使用）。
    /// </summary>
    public static StructuredSchema FlexibleObjectSchema { get; } = StructuredSchema.Object(
        [],
        allowAdditionalProperties: true,
        description: "通用对象结构载荷");

    /// <summary>
    /// 获取封装单个 <c>value</c> 字符串属性的结构化编解码器。
    /// </summary>
    public static IStructuredCodec<string> SingleStringCodec { get; } = new DelegateStructuredCodec<string>(
        element =>
        {
            if (element.ValueKind != JsonValueKind.Object ||
                !element.TryGetProperty("value", out var prop) ||
                prop.ValueKind != JsonValueKind.String)
            {
                return (false, string.Empty, "Expected string property 'value'.");
            }

            return (true, prop.GetString() ?? string.Empty, string.Empty);
        },
        value => StructuredPayload.FromJson($"{{\"value\":{JsonSerializer.Serialize(value)}}}"));

    /// <summary>
    /// 获取封装单个 <c>value</c> 有限双精度数值属性的结构化编解码器。
    /// </summary>
    public static IStructuredCodec<double> SingleNumberCodec { get; } = new DelegateStructuredCodec<double>(
        element =>
        {
            if (element.ValueKind != JsonValueKind.Object ||
                !element.TryGetProperty("value", out var prop) ||
                !prop.TryGetDouble(out var number) ||
                !double.IsFinite(number))
            {
                return (false, 0.0, "Expected finite numeric property 'value'.");
            }

            return (true, number, string.Empty);
        },
        value => StructuredPayload.FromJson($"{{\"value\":{value.ToString("R", CultureInfo.InvariantCulture)}}}"));

    /// <summary>
    /// 为值类型数据契约构造基于 <see cref="JsonSerializer"/> 的强类型结构化编解码器。
    /// </summary>
    /// <typeparam name="T">目标值类型数据契约。</typeparam>
    /// <returns>对应的 <see cref="IStructuredCodec{T}"/> 实例。</returns>
    public static IStructuredCodec<T> CreateStructJsonCodec<T>() where T : struct =>
        new DelegateStructuredCodec<T>(
            element =>
            {
                try
                {
                    var decoded = JsonSerializer.Deserialize<T>(element.GetRawText(), JsonOptions);
                    return (true, decoded, string.Empty);
                }
                catch (Exception ex)
                {
                    return (false, default, ex.Message);
                }
            },
            value => StructuredPayload.FromJson(JsonSerializer.Serialize(value, JsonOptions)));

    /// <summary>
    /// 为引用类型数据契约构造基于 <see cref="JsonSerializer"/> 的强类型结构化编解码器。
    /// </summary>
    /// <typeparam name="T">目标引用类型数据契约。</typeparam>
    /// <param name="fallbackFactory">解码失败时返回占位默认实例的纯工厂委托。</param>
    /// <returns>对应的 <see cref="IStructuredCodec{T}"/> 实例。</returns>
    public static IStructuredCodec<T> CreateClassJsonCodec<T>(Func<T> fallbackFactory) where T : class
    {
        ArgumentNullException.ThrowIfNull(fallbackFactory);
        return new DelegateStructuredCodec<T>(
            element =>
            {
                try
                {
                    var decoded = JsonSerializer.Deserialize<T>(element.GetRawText(), JsonOptions);
                    if (decoded is null)
                    {
                        return (false, fallbackFactory(), $"Failed to decode JSON payload into {typeof(T).Name}.");
                    }

                    return (true, decoded, string.Empty);
                }
                catch (Exception ex)
                {
                    return (false, fallbackFactory(), ex.Message);
                }
            },
            value => StructuredPayload.FromJson(JsonSerializer.Serialize(value, JsonOptions)));
    }

    /// <summary>
    /// 获取用于场景结构化载荷序列化的统一 <see cref="JsonSerializerOptions"/> 配置（枚举采用字符串表示）。
    /// </summary>
    internal static JsonSerializerOptions JsonOptions { get; } = CreateJsonOptions();

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var opts = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
        opts.Converters.Add(new JsonStringEnumConverter());
        return opts;
    }
}
