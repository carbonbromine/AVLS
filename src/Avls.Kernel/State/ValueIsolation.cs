// ============================================================================
// 模块分层：Layer 1 - State（Avls.Kernel.State）
// 文件职责：实现 Layer 1 统一的双路径值隔离机制（R07）：保守递归结构证明的 Direct
//           直接值路径，以及由运行时独占不可变字节缓冲区的 Codec 冻结/物化路径。
//           本文件不建立全局序列化注册表、通用反射克隆器或持久化协议。
// ============================================================================

using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Avls.Kernel.Primitives;

namespace Avls.Kernel.State;

/// <summary>
/// 表示状态项、消息载荷、参与者结果或事实记录所采用的值隔离存储路径。
/// </summary>
public enum ValueStorageMode
{
    /// <summary>
    /// 直接值存储路径：仅限通过 <see cref="DirectValueSafety"/> 保守证明无任何可变引用的类型，
    /// 读取与写入不经过字节编解码，不会静默降级为 JSON 序列化。
    /// </summary>
    Direct = 0,

    /// <summary>
    /// 隔离编解码路径：通过绑定的可信 <see cref="IValueCodec{T}"/> 将值冻结为运行时独占的字节数组，
    /// 每次读取均物化为全新独立实例，防止调用方持有的别名污染快照或草稿。
    /// </summary>
    Codec = 1,
}

/// <summary>
/// 定义用于隔离无法证明深度不可变类型的纯编解码契约。
/// </summary>
/// <typeparam name="T">待隔离的值或聚合类型。</typeparam>
/// <remarks>
/// 实现者属于可信装配配置，必须保证 <see cref="Encode"/> 与 <see cref="Decode"/> 为纯函数、确定性、
/// 无外部副作用且不保留可变对象别名。运行时会对 <see cref="Encode"/> 返回的字节数组进行防御性复制，
/// 并在 <see cref="Decode"/> 时仅暴露 <see cref="ReadOnlySpan{T}"/>，确保内部存储缓冲区不被外部改写。
/// </remarks>
public interface IValueCodec<T>
{
    /// <summary>
    /// 将非空逻辑值确定性地编码为独立字节序列。
    /// </summary>
    /// <param name="value">待冻结的逻辑值。</param>
    /// <returns>表示该值的非空字节数组。</returns>
    byte[] Encode(T value);

    /// <summary>
    /// 从运行时独占的只读字节切片物化一个全新的、与历史快照无共享可变引用的值实例。
    /// </summary>
    /// <param name="data">运行时内部持有的只读编码字节切片。</param>
    /// <returns>全新物化的逻辑值实例。</returns>
    T Decode(ReadOnlySpan<byte> data);
}

/// <summary>
/// 基于 <see cref="System.Text.Json"/> 的通用隔离编解码器实现。
/// </summary>
/// <typeparam name="T">可由 <see cref="JsonSerializer"/> 确定性往返序列化的类型。</typeparam>
/// <remarks>
/// 每次写入编码为 UTF-8 字节数组，每次读取反序列化为全新对象图。
/// 若类型包含循环引用、不受支持的成员或反序列化返回意外 <see langword="null"/>，将明确抛出异常。
/// 本类型仅作为可选隔离编解码器，不强制所有状态或公开 API 采用 JSON。
/// </remarks>
public sealed class JsonValueCodec<T> : IValueCodec<T>
{
    /// <summary>
    /// 不可变的 JSON 序列化选项快照；在构造时复制，防止调用方后续修改原选项对象破坏确定性。
    /// </summary>
    private readonly JsonSerializerOptions _options;

    /// <summary>
    /// 初始化 <see cref="JsonValueCodec{T}"/> 实例。
    /// </summary>
    /// <param name="options">可选的自定义 JSON 选项；为 <see langword="null"/> 时使用默认选项。构造时会复制一份只读副本。</param>
    public JsonValueCodec(JsonSerializerOptions? options = null)
    {
        _options = options is null ? new JsonSerializerOptions() : new JsonSerializerOptions(options);
        _options.MakeReadOnly(populateMissingResolver: true);
    }

    /// <summary>
    /// 使用只读 UTF-8 JSON 选项将 <paramref name="value"/> 编码为新分配的字节数组。
    /// </summary>
    /// <param name="value">待编码的非空值。</param>
    /// <returns>新分配的 UTF-8 JSON 字节数组。</returns>
    /// <exception cref="InvalidOperationException">当 JSON 序列化因循环引用或不受支持的类型失败时抛出。</exception>
    public byte[] Encode(T value)
    {
        try
        {
            return JsonSerializer.SerializeToUtf8Bytes(value, _options);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new InvalidOperationException(
                $"JsonValueCodec<{typeof(T).Name}> failed to encode value: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// 从 UTF-8 JSON 只读字节切片反序列化出全新独立的 <typeparamref name="T"/> 实例。
    /// </summary>
    /// <param name="data">UTF-8 JSON 字节切片。</param>
    /// <returns>全新反序列化的值实例。</returns>
    /// <exception cref="InvalidOperationException">当字节数据非法、类型不受支持或反序列化结果为 <see langword="null"/> 时抛出。</exception>
    public T Decode(ReadOnlySpan<byte> data)
    {
        try
        {
            var decoded = JsonSerializer.Deserialize<T>(data, _options);
            if (decoded is null)
            {
                throw new InvalidOperationException(
                    $"JsonValueCodec<{typeof(T).Name}> decoded null from non-empty frozen payload.");
            }

            return decoded;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new InvalidOperationException(
                $"JsonValueCodec<{typeof(T).Name}> failed to decode value: {ex.Message}", ex);
        }
    }
}

/// <summary>
/// 基于显式委托的自定义字节隔离编解码器，适用于二进制协议或定制高效编码场景。
/// </summary>
/// <typeparam name="T">待隔离的值或聚合类型。</typeparam>
/// <remarks>
/// 本实现会在传入 <c>decode</c> 委托前复制只读切片为独立 <see cref="byte"/> 数组，
/// 配合内核在写入时的防御性复制，保证内部字节缓冲区与外部委托彻底解耦。
/// </remarks>
public sealed class DelegateValueCodec<T> : IValueCodec<T>
{
    private readonly Func<T, byte[]> _encode;
    private readonly Func<byte[], T> _decode;

    /// <summary>
    /// 使用纯编码与解码委托构造 <see cref="DelegateValueCodec{T}"/>。
    /// </summary>
    /// <param name="encode">将 <typeparamref name="T"/> 编码为非空字节数组的纯函数。</param>
    /// <param name="decode">将字节数组解码为全新 <typeparamref name="T"/> 实例的纯函数。</param>
    /// <exception cref="ArgumentNullException">当 <paramref name="encode"/> 或 <paramref name="decode"/> 为 <see langword="null"/> 时抛出。</exception>
    public DelegateValueCodec(Func<T, byte[]> encode, Func<byte[], T> decode)
    {
        ArgumentNullException.ThrowIfNull(encode);
        ArgumentNullException.ThrowIfNull(decode);
        _encode = encode;
        _decode = decode;
    }

    /// <summary>
    /// 调用绑定的纯编码委托将值转换为字节数组。
    /// </summary>
    /// <param name="value">待编码的非空值。</param>
    /// <returns>委托返回的字节数组（内核随后会进行防御性复制）。</returns>
    public byte[] Encode(T value) => _encode(value);

    /// <summary>
    /// 复制只读切片后调用绑定的纯解码委托物化新实例。
    /// </summary>
    /// <param name="data">运行时独占的只读字节切片。</param>
    /// <returns>全新解码的值实例。</returns>
    public T Decode(ReadOnlySpan<byte> data) => _decode(data.ToArray());
}

/// <summary>
/// 提供保守的深度不可变类型静态图验证器，用于守卫 <see cref="ValueStorageMode.Direct"/> 直接值路径。
/// </summary>
/// <remarks>
/// <para>
/// 本验证器不维护任何静态可变缓存，仅在运行时装配注册阶段运行一次，避免影响热路径与跨实例隔离。
/// 证明原则宁可保守拒绝（引导调用方改用 <see cref="IValueCodec{T}"/>），绝不误放行任何可能持有可变引用的类型：
/// </para>
/// <list type="bullet">
/// <item><description>放行明确白名单内的原始数值类型、<see cref="string"/>、<see cref="Guid"/>、<see cref="TimeSpan"/>、Layer 0 四原语及标注 <c>[KernelProvenImmutable]</c> 的内核只读身份值类型。</description></item>
/// <item><description>放行任意 <see langword="enum"/>，以及底层元素通过递归证明的 <see cref="Nullable{T}"/> 与 <see cref="ImmutableArray{T}"/>。</description></item>
/// <item><description>放行标注 <see langword="readonly"/>、非 <c>Explicit</c> 布局且所有实例字段递归通过证明的用户 <see langword="struct"/>。</description></item>
/// <item><description>放行 <see langword="sealed"/>、非 <c>Explicit</c> 布局且沿继承链直至 <see cref="object"/> 的全部实例字段均为 <c>initonly</c>（C# <see langword="readonly"/> / <see langword="init"/>）并递归通过证明的引用类型。</description></item>
/// <item><description>明确拒绝数组、委托、接口、非密封类、非只读结构体、指针/原生句柄（<see cref="IntPtr"/>/<see cref="UIntPtr"/>）、<see cref="object"/>、<c>ImmutableDictionary</c>/<c>ImmutableList</c>（内部持有可能可变的比较器接口引用）及含可变字段的结构体。</description></item>
/// </list>
/// </remarks>
public static class DirectValueSafety
{
    /// <summary>
    /// 无需展开 CLR 内部字段即可确认深度不可变的密封 BCL 与 Layer 0 白名单类型集合。
    /// </summary>
    /// <remarks>
    /// 本集合内容在构造后永不修改，且刻意不包含 <c>DateTime</c> / <c>DateTimeOffset</c> 等墙钟类型，
    /// 引导权威状态使用 <see cref="LogicalInstant"/> 与 <see cref="TimeSpan"/>。
    /// </remarks>
    private static readonly ImmutableHashSet<Type> WhitelistedTypes = ImmutableHashSet.Create(
        typeof(bool),
        typeof(byte),
        typeof(sbyte),
        typeof(short),
        typeof(ushort),
        typeof(int),
        typeof(uint),
        typeof(long),
        typeof(ulong),
        typeof(char),
        typeof(float),
        typeof(double),
        typeof(decimal),
        typeof(Half),
        typeof(Int128),
        typeof(UInt128),
        typeof(string),
        typeof(Guid),
        typeof(TimeSpan),
        typeof(Rune),
        typeof(Index),
        typeof(Range),
        typeof(LogicalInstant),
        typeof(NamespaceId),
        typeof(Revision),
        typeof(SymbolName));

    /// <summary>
    /// 尝试证明指定类型在安全托管 C# 语义下完全深度不可变。
    /// </summary>
    /// <param name="type">待检查的封闭 CLR 类型。</param>
    /// <param name="failureReason">若返回 <see langword="false"/>，输出包含精确类型与字段路径的拒绝原因；成功时为空字符串。</param>
    /// <returns>若保守证明成功则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="type"/> 为 <see langword="null"/> 时抛出。</exception>
    public static bool TryVerifyDeeplyImmutable(Type type, out string failureReason)
    {
        ArgumentNullException.ThrowIfNull(type);
        var visiting = new HashSet<Type>();
        var verified = new HashSet<Type>();
        return VerifyRecursive(type, type.Name, visiting, verified, out failureReason);
    }

    /// <summary>
    /// 断言指定类型满足深度不可变直接值契约；否则抛出携带详细字段路径的异常。
    /// </summary>
    /// <param name="type">待断言的封闭 CLR 类型。</param>
    /// <exception cref="ArgumentNullException">当 <paramref name="type"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="InvalidOperationException">当类型无法被保守证明为深度不可变时抛出。</exception>
    public static void EnsureDeeplyImmutable(Type type)
    {
        if (!TryVerifyDeeplyImmutable(type, out var reason))
        {
            throw new InvalidOperationException(
                $"Type '{type.FullName ?? type.Name}' is not proven deeply immutable for Direct storage: {reason} " +
                "Register with an explicit IValueCodec<T> instead.");
        }
    }

    /// <summary>
    /// 递归检查类型及其全部实例字段可达对象图是否严格不可变。
    /// </summary>
    private static bool VerifyRecursive(
        Type type,
        string path,
        HashSet<Type> visiting,
        HashSet<Type> verified,
        out string failureReason)
    {
        // 1. 先检查已完成证明的集合与当前 DFS 活动栈：
        //    对全密封且全部字段 initonly 的引用类型环路，环上每个节点均不可变，提前终止可防止栈溢出。
        if (verified.Contains(type) || visiting.Contains(type))
        {
            failureReason = string.Empty;
            return true;
        }

        // 2. 优先匹配经人工审计的白名单、枚举与内核身份值类型，避免误判 string 等 CLR 内部私有布局。
        if (WhitelistedTypes.Contains(type)
            || type.IsEnum
            || (type.IsValueType
                && type.Assembly == typeof(DirectValueSafety).Assembly
                && type.IsDefined(typeof(KernelProvenImmutableAttribute), inherit: false)))
        {
            verified.Add(type);
            failureReason = string.Empty;
            return true;
        }

        // 3. 明确拒绝指针、原生整数句柄、开放泛型、byref/ref-struct、数组、委托、接口与顶层基类。
        //    这些类型要么可绕过托管类型安全，要么在运行期可承载任意可变子类型实例。
        if (type.IsPointer || type.IsByRef || type.IsByRefLike || type.ContainsGenericParameters)
        {
            failureReason = $"'{path}' uses unsupported pointer, by-ref, ref-struct, or open generic type '{type.Name}'.";
            return false;
        }

        if (type == typeof(nint) || type == typeof(nuint))
        {
            failureReason = $"'{path}' contains native pointer handle type '{type.Name}', which cannot be proven immutable.";
            return false;
        }

        if (type.IsArray)
        {
            failureReason = $"'{path}' is a mutable array type '{type.Name}'.";
            return false;
        }

        if (typeof(Delegate).IsAssignableFrom(type))
        {
            failureReason = $"'{path}' is a delegate type '{type.Name}', which may capture mutable closures.";
            return false;
        }

        if (type.IsInterface)
        {
            failureReason = $"'{path}' is an interface '{type.Name}', whose runtime implementation may be mutable.";
            return false;
        }

        if (type == typeof(object) || type == typeof(ValueType) || type == typeof(Enum))
        {
            failureReason = $"'{path}' is non-concrete base type '{type.Name}', which may hold mutable runtime values.";
            return false;
        }

        // 4. 特殊解包 Nullable<T> 与 ImmutableArray<T>：
        //    - Nullable<T> 在 BCL 中未标注 readonly 特性，但其语义等价于 T 的值拷贝加 bool 标记。
        //    - ImmutableArray<T> 仅封装单个私有 T[] 且不持有外部比较器接口；当 T 经证明为值类型或密封不可变类时，
        //      不存在数组协变风险，在安全托管代码中深度不可变。
        var nullableUnderlying = Nullable.GetUnderlyingType(type);
        if (nullableUnderlying is not null)
        {
            if (!VerifyRecursive(nullableUnderlying, $"{path}.Value", visiting, verified, out failureReason))
            {
                return false;
            }

            verified.Add(type);
            return true;
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ImmutableArray<>))
        {
            var elementType = type.GetGenericArguments()[0];
            if (!VerifyRecursive(elementType, $"{path}[]", visiting, verified, out failureReason))
            {
                return false;
            }

            verified.Add(type);
            return true;
        }

        // 5. 禁止 Explicit 显式内存布局，防止通过字段重叠将引用字段与整数重叠伪造别名。
        if (type.IsExplicitLayout)
        {
            failureReason = $"'{path}' uses StructLayout(LayoutKind.Explicit), which cannot be verified alias-free.";
            return false;
        }

        const BindingFlags instanceFields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        // 6. 用户结构体必须显式声明 readonly，且所有实例字段递归深度不可变。
        //    仅凭 struct / record struct / unmanaged 关键字不足以证明无可变引用。
        if (type.IsValueType)
        {
            if (!type.IsDefined(typeof(IsReadOnlyAttribute), inherit: false))
            {
                failureReason = $"'{path}' is struct '{type.Name}' without the 'readonly' modifier.";
                return false;
            }

            visiting.Add(type);
            try
            {
                foreach (var field in type.GetFields(instanceFields))
                {
                    if (!field.IsInitOnly)
                    {
                        failureReason = $"'{path}.{field.Name}' is a mutable field on struct '{type.Name}'.";
                        return false;
                    }

                    if (!VerifyRecursive(field.FieldType, $"{path}.{field.Name}", visiting, verified, out failureReason))
                    {
                        return false;
                    }
                }
            }
            finally
            {
                visiting.Remove(type);
            }

            verified.Add(type);
            failureReason = string.Empty;
            return true;
        }

        // 7. 引用类型必须为 sealed（防止可变子类传入），且整条基类链上所有实例字段均为 initonly 且递归不可变。
        //    ImmutableDictionary / ImmutableList 等集合虽部分密封，但包含 IEqualityComparer / 可变内部字段，会在此被自动拒绝。
        if (!type.IsSealed)
        {
            failureReason = $"'{path}' is non-sealed reference type '{type.Name}'; a mutable subclass could be supplied at runtime.";
            return false;
        }

        visiting.Add(type);
        try
        {
            for (var cursor = type; cursor is not null && cursor != typeof(object); cursor = cursor.BaseType)
            {
                if (cursor.IsExplicitLayout)
                {
                    failureReason = $"'{path}' inherits from '{cursor.Name}' with Explicit layout.";
                    return false;
                }

                foreach (var field in cursor.GetFields(instanceFields))
                {
                    if (!field.IsInitOnly)
                    {
                        failureReason = $"'{path}.{field.Name}' on '{cursor.Name}' is not readonly/init-only.";
                        return false;
                    }

                    if (!VerifyRecursive(field.FieldType, $"{path}.{field.Name}", visiting, verified, out failureReason))
                    {
                        return false;
                    }
                }
            }
        }
        finally
        {
            visiting.Remove(type);
        }

        verified.Add(type);
        failureReason = string.Empty;
        return true;
    }
}

/// <summary>
/// 非泛型内部值隔离抽象基类，供状态槽位与事实记录以统一方式持有隔离策略。
/// </summary>
internal abstract class ValueSlotIsolation
{
    /// <summary>
    /// 获取当前槽位绑定的 CLR 准确值类型。
    /// </summary>
    internal abstract Type ValueType { get; }

    /// <summary>
    /// 获取当前槽位使用的隔离存储路径（Direct 或 Codec）。
    /// </summary>
    internal abstract ValueStorageMode Mode { get; }

    /// <summary>
    /// 获取一个值，指示当前槽位是否显式允许存储 <see langword="null"/>。
    /// </summary>
    internal abstract bool AllowNull { get; }

    /// <summary>
    /// 将已冻结的内部表示物化为指定类型 <typeparamref name="T"/>；类型不匹配时抛出异常。
    /// </summary>
    /// <typeparam name="T">调用方请求的准确目标类型。</typeparam>
    /// <param name="stored">内部已冻结表示。</param>
    /// <returns>隔离后的值实例。</returns>
    internal T MaterializeAs<T>(object? stored)
    {
        if (this is not ValueSlotIsolation<T> typed)
        {
            throw new InvalidOperationException(
                $"Value type mismatch: expected '{ValueType.FullName}', got '{typeof(T).FullName}'.");
        }

        return typed.Materialize(stored);
    }
}

/// <summary>
/// 强类型内部值隔离器，统一实现 Direct 直接存储与 Codec 独占字节冻结/物化语义。
/// </summary>
/// <typeparam name="T">受隔离的值或聚合类型。</typeparam>
/// <remarks>
/// Direct 路径读取零编码分配；Codec 路径在 <see cref="Freeze"/> 时防御性复制字节数组，
/// 在 <see cref="Materialize"/> 时始终解码为全新实例，确保写入后改原对象或读取后改返回值均不影响权威存储。
/// </remarks>
internal sealed class ValueSlotIsolation<T> : ValueSlotIsolation
{
    private readonly IValueCodec<T>? _codec;
    private readonly bool _allowNull;

    private ValueSlotIsolation(IValueCodec<T>? codec, bool allowNull)
    {
        _codec = codec;
        _allowNull = allowNull;
    }

    /// <inheritdoc />
    internal override Type ValueType => typeof(T);

    /// <inheritdoc />
    internal override ValueStorageMode Mode => _codec is null ? ValueStorageMode.Direct : ValueStorageMode.Codec;

    /// <inheritdoc />
    internal override bool AllowNull => _allowNull;

    /// <summary>
    /// 创建直接值隔离器，并在创建时强制执行 <see cref="DirectValueSafety.EnsureDeeplyImmutable"/> 校验。
    /// </summary>
    /// <param name="allowNull">是否显式允许 <see langword="null"/> 值。</param>
    /// <returns>新的直接值隔离器。</returns>
    internal static ValueSlotIsolation<T> CreateDirect(bool allowNull = false)
    {
        DirectValueSafety.EnsureDeeplyImmutable(typeof(T));
        return new ValueSlotIsolation<T>(codec: null, allowNull);
    }

    /// <summary>
    /// 创建编解码隔离器。
    /// </summary>
    /// <param name="codec">非空可信隔离编解码器。</param>
    /// <param name="allowNull">是否显式允许 <see langword="null"/> 值。</param>
    /// <returns>新的编解码隔离器。</returns>
    internal static ValueSlotIsolation<T> CreateCodec(IValueCodec<T> codec, bool allowNull = false)
    {
        ArgumentNullException.ThrowIfNull(codec);
        return new ValueSlotIsolation<T>(codec, allowNull);
    }

    /// <summary>
    /// 按所选隔离路径将输入值冻结为运行时内部独占表示。
    /// </summary>
    /// <param name="value">外部或参与者提供的逻辑值。</param>
    /// <returns>Direct 路径返回原值；Codec 路径返回运行时独占的 <see cref="byte"/> 数组拷贝；显式允许 null 且输入为 null 时返回 <see langword="null"/>。</returns>
    internal object? Freeze(T value)
    {
        // 1. 先检查未声明的 null，确保缺失槽位与显式空值语义严格区分。
        if (value is null)
        {
            if (!_allowNull)
            {
                throw new ArgumentNullException(
                    nameof(value),
                    $"Null value is not allowed for '{typeof(T).Name}' unless explicitly registered with allowNull: true.");
            }

            return null;
        }

        // 2. Direct 路径已由注册期静态图验证证明深度不可变，直接返回原值，避免无谓编解码开销。
        if (_codec is null)
        {
            return value;
        }

        // 3. Codec 路径编码后立即防御性复制字节数组，防止 codec 实现缓存并复用同一数组导致别名污染。
        var encoded = _codec.Encode(value);
        if (encoded is null)
        {
            throw new InvalidOperationException(
                $"IValueCodec<{typeof(T).Name}>.Encode returned null for a non-null value.");
        }

        var ownedCopy = new byte[encoded.Length];
        if (encoded.Length > 0)
        {
            Buffer.BlockCopy(encoded, 0, ownedCopy, 0, encoded.Length);
        }

        return ownedCopy;
    }

    /// <summary>
    /// 将运行时内部独占表示物化为调用方可安全读取的值实例。
    /// </summary>
    /// <param name="stored">由 <see cref="Freeze"/> 生成的内部存储对象。</param>
    /// <returns>Direct 路径直接拆箱/转型返回（零额外分配）；Codec 路径每次解码生成全新对象。</returns>
    internal T Materialize(object? stored)
    {
        // 1. 处理显式允许的 null 存储值。
        if (stored is null)
        {
            if (!_allowNull)
            {
                throw new InvalidOperationException(
                    $"Stored slot for '{typeof(T).Name}' unexpectedly contained null.");
            }

            return default!;
        }

        // 2. Direct 路径零拷贝返回。
        if (_codec is null)
        {
            return (T)stored;
        }

        // 3. Codec 路径仅暴露 ReadOnlySpan<byte> 给解码器，确保运行时内部缓冲不可被解码器就地修改。
        var ownedBytes = (byte[])stored;
        var decoded = _codec.Decode(ownedBytes.AsSpan());
        if (decoded is null && !_allowNull)
        {
            throw new InvalidOperationException(
                $"IValueCodec<{typeof(T).Name}>.Decode returned null for a non-null frozen value.");
        }

        return decoded;
    }
}
