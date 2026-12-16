// ============================================================================
// 模块分层：Framework - Contracts（Avls.Framework）
// 文件职责：为一次装配绑定一个封闭 CLR 类型，Schema、纯验证和解码共用同一棵契约树。
// ============================================================================

using System.Text;
using System.Text.Json;
using Avls.Kernel.Foundation.Primitives;

namespace Avls.Framework;

/// <summary>生成的处理适配器和状态声明共同采用的双向契约。</summary>
/// <typeparam name="T">装配阶段由声明确定的载荷类型，不读取用户传入的类型标签。</typeparam>
/// <remarks>
/// 只读契约可被多个只读查询并用。既不缓存 JSON 文档，也不复用解码结果。
/// 原始载荷由内核触发验证，读取时重复检查，保证调用入口和实际消费的解释完全一致。
/// </remarks>
internal sealed class ContractCodec<T>
{
    private readonly ContractNode _root;

    internal ContractCodec(
        bool nullable = false, string? description = null, double? min = null,
        double? max = null, string? collectionNullability = null)
    {
        _root = ContractNode.Build(typeof(T), nullable, description, min, max, collectionNullability);
        Schema = _root.Schema().ToJsonString(new JsonSerializerOptions { MaxDepth = 64 });
    }

    internal string Schema { get; }

    // 只在 Build 核对显式依赖时生成。与对外 Schema 共用相同节点，去掉注释并保留精确数值宽度。
    internal System.Text.Json.Nodes.JsonObject BindingSchema() => _root.Schema(forBinding: true);

    internal EncodedValue Encode(T value)
    {
        var encoded = ContractJson.Encode(value);
        if (!Validate(encoded)) throw new JsonException("编码结果与已绑定契约不匹配。");
        return encoded;
    }

    internal bool Validate(EncodedValue value)
    {
        // 1. 在复制字节前拒绝非法物理长度；验证不构造插件对象，也不能执行用户的构造函数或属性 setter。
        if (value is null || value.Length is 0 or > ContractJson.MaxBytes) return false;
        try
        {
            using var document = Parse(value);
            return _root.Accept(document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException)
        {
            // JsonElement 对非法 Unicode 转义可能在读取字段名或字符串时才抛出异常。
            return false;
        }
    }

    internal T Decode(EncodedValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length is 0 or > ContractJson.MaxBytes)
            throw new JsonException("载荷长度无效。");

        // 2. 先完整验证，再从已绑定的构造函数创建新对象图。构造失败向上传播，由事务守卫封锁部分修改。
        using var document = Parse(value);
        if (!_root.Accept(document.RootElement)) throw new JsonException("数据不符合绑定契约。");
        return (T)_root.Read(document.RootElement)!;
    }

    private static JsonDocument Parse(EncodedValue value)
    {
        var bytes = value.ToArray();
        _ = ContractJson.StrictUtf8.GetCharCount(bytes);
        return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = ContractJson.MaxDepth });
    }
}

/// <summary>在消费端将已取得的只读 JSON 值映射到本地契约，不发起调用或访问提供方类型。</summary>
public static class ContractValues
{
    private static class Local<T>
    {
        internal static readonly ContractNode Root = ContractNode.Build(typeof(T), false, null, null, null, null);
    }

    /// <summary>按本地声明严格检查并读取一个独立值。可空引用的根空值应先检查 ValueKind。</summary>
    /// <typeparam name="T">消费者自己的标量、记录或集合类型。</typeparam>
    /// <param name="value">调用成功后取得的结果或子字段。</param>
    /// <returns>新建的本地值，不共享提供方可写对象。</returns>
    public static T ReadAs<T>(this JsonElement value)
    {
        var root = Local<T>.Root;
        if (!root.Accept(value)) throw new JsonException("结果不符合本地数据契约。");
        return (T)root.Read(value)!;
    }
}
