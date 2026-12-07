// ============================================================================
// 模块分层：K0 - Foundation.State（Avls.Kernel.Foundation.State）
// 文件职责：实现状态槽位、事务入参及返回值跨边界的双向深度隔离机制，包含深度不可变
//           白名单静态检查 DirectValueSafety、IValueCodec<T> 及字节缓冲防御性复制。
// ============================================================================

using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Avls.Kernel.Foundation.Primitives;

namespace Avls.Kernel.Foundation.State;

/// <summary>
/// 指定状态槽位或事务边界载荷的存储与隔离模式。
/// </summary>
public enum ValueStorageMode
{
    /// <summary>
    /// 直接不可变模式：类型经 <see cref="DirectValueSafety"/> 递归验证为深度不可变后直接存储与返回。
    /// </summary>
    Direct = 0,

    /// <summary>
    /// 编解码隔离模式：通过显式 <see cref="IValueCodec{T}"/> 在写入/入帧时编码并拷贝字节缓冲，读取/出帧时重新解码物化。
    /// </summary>
    Codec = 1
}

/// <summary>
/// 定义可变或复杂类型的显式跨边界编码与物化隔离契约。
/// </summary>
/// <typeparam name="T">需要跨状态快照、事务草稿或调用边界进行深度隔离的值或对象类型。</typeparam>
/// <remarks>
/// <para>
/// <see cref="Encode"/> 返回的字节数组在入库/入帧时会被内核立即执行防御性拷贝，
/// 避免调用方持有或后续篡改原字节数组。<see cref="Decode"/> 每次必须物化全新独立实例，
/// 严禁返回共享静态可变对象或缓存权威引用。
/// </para>
/// </remarks>
public interface IValueCodec<T>
{
    /// <summary>
    /// 将输入值编码为独立字节序列，用于隔离冻结存储。
    /// </summary>
    /// <param name="value">待冻结的输入值（若允许可空则可能为 <see langword="null"/>）。</param>
    /// <returns>包含完整序列化表示的非空字节数组。</returns>
    byte[] Encode(T value);

    /// <summary>
    /// 从只读字节跨度中解码并物化全新独立的实例。
    /// </summary>
    /// <param name="payload">受内核保护的只读编码字节跨度。</param>
    /// <returns>新构造的隔离实例。</returns>
    T Decode(ReadOnlySpan<byte> payload);
}

/// <summary>
/// 委托形式的只读字节跨度解码签名，供 <see cref="DelegateValueCodec{T}"/> 使用。
/// </summary>
/// <typeparam name="T">解码输出的目标类型。</typeparam>
/// <param name="payload">受内核保护的只读编码字节跨度。</param>
/// <returns>新构造的隔离实例。</returns>
public delegate T ValueDecoder<out T>(ReadOnlySpan<byte> payload);

/// <summary>
/// 基于 <see cref="JsonSerializer"/> 的通用 <see cref="IValueCodec{T}"/> 默认实现，适用于可 JSON 往返序列化的 DTO 或聚合类型。
/// </summary>
/// <typeparam name="T">需经 JSON 往返隔离的类型。</typeparam>
public sealed class JsonValueCodec<T> : IValueCodec<T>
{
    private readonly JsonSerializerOptions? _options;

    /// <summary>
    /// 使用可选的 JSON 序列化配置构造 <see cref="JsonValueCodec{T}"/>。
    /// </summary>
    /// <param name="options">可选的 <see cref="JsonSerializerOptions"/>；为 <see langword="null"/> 时使用框架默认选项。</param>
    public JsonValueCodec(JsonSerializerOptions? options = null)
    {
        _options = options;
    }

    /// <summary>
    /// 将值序列化为 UTF-8 JSON 字节数组。
    /// </summary>
    /// <param name="value">待编码的输入值。</param>
    /// <returns>UTF-8 JSON 字节数组。</returns>
    public byte[] Encode(T value) => JsonSerializer.SerializeToUtf8Bytes(value, _options);

    /// <summary>
    /// 从 UTF-8 JSON 字节跨度反序列化为全新独立实例。
    /// </summary>
    /// <param name="payload">UTF-8 JSON 只读字节跨度。</param>
    /// <returns>反序列化得到的全新实例；若 JSON 文本为 <c>null</c> 则返回 <see langword="default"/>。</returns>
    public T Decode(ReadOnlySpan<byte> payload) => JsonSerializer.Deserialize<T>(payload, _options)!;
}

/// <summary>
/// 基于显式编码委托与解码委托构建的 <see cref="IValueCodec{T}"/> 适配器。
/// </summary>
/// <typeparam name="T">需要隔离的类型。</typeparam>
public sealed class DelegateValueCodec<T> : IValueCodec<T>
{
    private readonly Func<T, byte[]> _encode;
    private readonly ValueDecoder<T> _decode;

    /// <summary>
    /// 使用指定的编码函数与解码函数构造 <see cref="DelegateValueCodec{T}"/>。
    /// </summary>
    /// <param name="encode">将 <typeparamref name="T"/> 编码为非空字节数组的委托。</param>
    /// <param name="decode">从 <see cref="ReadOnlySpan{T}"/> 解码物化 <typeparamref name="T"/> 的委托。</param>
    /// <exception cref="ArgumentNullException">当 <paramref name="encode"/> 或 <paramref name="decode"/> 为 <see langword="null"/> 时抛出。</exception>
    public DelegateValueCodec(Func<T, byte[]> encode, ValueDecoder<T> decode)
    {
        ArgumentNullException.ThrowIfNull(encode);
        ArgumentNullException.ThrowIfNull(decode);

        _encode = encode;
        _decode = decode;
    }

    /// <inheritdoc/>
    public byte[] Encode(T value) => _encode(value);

    /// <inheritdoc/>
    public T Decode(ReadOnlySpan<byte> payload) => _decode(payload);
}

/// <summary>
/// 提供编译期与运行期保守的深度不可变类型安全检查，禁止未隔离的可变引用进入权威状态或事务边界。
/// </summary>
internal static class DirectValueSafety
{
    /// <summary>
    /// 经过人工与设计审查确认深度不可变的基础类型白名单（集合自身不可变）。
    /// </summary>
    internal static readonly ImmutableHashSet<Type> WhitelistedTypes = ImmutableHashSet.Create(
        typeof(bool),
        typeof(byte),
        typeof(sbyte),
        typeof(char),
        typeof(short),
        typeof(ushort),
        typeof(int),
        typeof(uint),
        typeof(long),
        typeof(ulong),
        typeof(float),
        typeof(double),
        typeof(decimal),
        typeof(string),
        typeof(Guid),
        typeof(TimeSpan),
        typeof(Half),
        typeof(Int128),
        typeof(UInt128),
        typeof(Rune),
        typeof(Index),
        typeof(Range),
        typeof(LogicalInstant),
        typeof(LogicalInterval),
        typeof(Revision),
        typeof(NamespaceId),
        typeof(SymbolName),
        typeof(RuntimeId),
        typeof(OwnerId),
        typeof(WorkId),
        typeof(WorkOrderKey),
        typeof(TransactionToken),
        typeof(Unit));

    /// <summary>
    /// 校验指定类型是否可在无编解码器的情况下直接安全存储；若不安全则抛出 <see cref="InvalidOperationException"/>。
    /// </summary>
    internal static void ValidateOrThrow(Type type)
    {
        if (!IsDeeplyImmutable(type, out var reason))
        {
            throw new InvalidOperationException(
                $"Type '{type.FullName ?? type.Name}' is not conservatively proven deeply immutable for direct storage: {reason} Provide an explicit IValueCodec<T>.");
        }
    }

    /// <summary>
    /// 保守判断类型是否深度不可变；任何不确定结构均拒绝并要求显式编解码器。
    /// </summary>
    internal static bool IsDeeplyImmutable(Type type, out string reason)
    {
        ArgumentNullException.ThrowIfNull(type);
        var visiting = new HashSet<Type>();
        var verified = new HashSet<Type>();
        return CheckType(type, visiting, verified, out reason);
    }

    private static bool CheckType(Type type, HashSet<Type> visiting, HashSet<Type> verified, out string reason)
    {
        // 1. 显式拒绝指针、非托管整数、ref struct（by-ref-like）、未闭合泛型、数组、接口、委托与无类型约束的 object，
        //    因为运行时真实实例可能携带任意可变实现或无法安全跨越对象存储边界。
        if (type.IsPointer || type.IsByRef || type.IsByRefLike || type.ContainsGenericParameters ||
            type == typeof(nint) || type == typeof(nuint))
        {
            reason = "Pointers, by-ref-like types, open generics, and native-sized integers are not allowed.";
            return false;
        }

        if (type.IsArray)
        {
            reason = "Arrays are mutable reference types.";
            return false;
        }

        if (type.IsInterface)
        {
            reason = "Interfaces may conceal mutable runtime implementations.";
            return false;
        }

        if (typeof(Delegate).IsAssignableFrom(type))
        {
            reason = "Delegates may capture mutable closure state.";
            return false;
        }

        if (type == typeof(object))
        {
            reason = "System.Object can hold arbitrary mutable references.";
            return false;
        }

        if (WhitelistedTypes.Contains(type) || verified.Contains(type))
        {
            reason = string.Empty;
            return true;
        }

        if (type.IsEnum)
        {
            reason = string.Empty;
            return true;
        }

        if (type.Assembly == typeof(DirectValueSafety).Assembly &&
            type.IsDefined(typeof(KernelProvenImmutableAttribute), inherit: false))
        {
            reason = string.Empty;
            return true;
        }

        // 2. 递归处理 Nullable<T> 与 ImmutableArray<T>；同时显式拒绝 ImmutableDictionary / ImmutableList 等
        //    可能内含接口比较器字段的不可变集合类。
        if (Nullable.GetUnderlyingType(type) is Type nullableUnderlying)
        {
            return CheckType(nullableUnderlying, visiting, verified, out reason);
        }

        if (type.IsGenericType)
        {
            var genericDef = type.GetGenericTypeDefinition();
            if (genericDef == typeof(ImmutableArray<>))
            {
                return CheckType(type.GetGenericArguments()[0], visiting, verified, out reason);
            }

            if (type.Namespace == "System.Collections.Immutable")
            {
                reason = $"Immutable collection '{type.Name}' may retain comparer interfaces or complex graphs; use ImmutableArray<T> or an explicit IValueCodec<T>.";
                return false;
            }
        }

        // 3. 防御自引用递归类型无限循环；若正在校验当前类型链，暂认为环内结构依赖其余字段判定。
        if (!visiting.Add(type))
        {
            reason = string.Empty;
            return true;
        }

        try
        {
            if (type.IsClass)
            {
                if (!type.IsSealed)
                {
                    reason = "Non-sealed classes may be subclassed with mutable state.";
                    return false;
                }

                if (!CheckHierarchyFields(type, visiting, verified, out reason))
                {
                    return false;
                }

                verified.Add(type);
                reason = string.Empty;
                return true;
            }

            if (type.IsValueType)
            {
                if (type.IsExplicitLayout)
                {
                    reason = "Structs with LayoutKind.Explicit are rejected.";
                    return false;
                }

                if (!type.IsDefined(typeof(IsReadOnlyAttribute), inherit: false))
                {
                    reason = "Mutable structs (non-readonly) are rejected.";
                    return false;
                }

                if (!CheckFields(type, visiting, verified, out reason))
                {
                    return false;
                }

                verified.Add(type);
                reason = string.Empty;
                return true;
            }

            reason = "Unsupported type kind.";
            return false;
        }
        finally
        {
            visiting.Remove(type);
        }
    }

    private static bool CheckHierarchyFields(Type sealedClass, HashSet<Type> visiting, HashSet<Type> verified, out string reason)
    {
        for (var current = sealedClass; current is not null && current != typeof(object); current = current.BaseType)
        {
            if (current.IsExplicitLayout)
            {
                reason = $"Class '{current.Name}' uses LayoutKind.Explicit.";
                return false;
            }

            if (!CheckFields(current, visiting, verified, out reason))
            {
                return false;
            }
        }

        reason = string.Empty;
        return true;
    }

    private static bool CheckFields(Type type, HashSet<Type> visiting, HashSet<Type> verified, out string reason)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        foreach (var field in type.GetFields(flags))
        {
            if (!field.IsInitOnly)
            {
                reason = $"Field '{type.Name}.{field.Name}' is not readonly/initonly.";
                return false;
            }

            if (!CheckType(field.FieldType, visiting, verified, out var fieldReason))
            {
                reason = $"Field '{type.Name}.{field.Name}' ({field.FieldType.Name}) is not deeply immutable: {fieldReason}";
                return false;
            }
        }

        reason = string.Empty;
        return true;
    }
}

/// <summary>
/// 抽象类型擦除后的值隔离槽位操作契约，供状态存储与事务分派层统一调用。
/// </summary>
internal abstract class ValueSlotIsolation
{
    /// <summary>获取受保护的值类型。</summary>
    internal abstract Type ValueType { get; }

    /// <summary>获取隔离模式（直接存储或编解码隔离）。</summary>
    internal abstract ValueStorageMode StorageMode { get; }

    /// <summary>获取是否允许存储或传递 <see langword="null"/>。</summary>
    internal abstract bool AllowNull { get; }

    /// <summary>将内部冻结表示物化为强类型目标值，避免调用方使用类型强转与可空忽略。</summary>
    internal TTarget MaterializeAs<TTarget>(object? stored)
    {
        if (this is ValueSlotIsolation<TTarget> typed)
        {
            return typed.Materialize(stored);
        }

        throw new InvalidOperationException(
            $"ValueSlotIsolation type mismatch: slot holds '{ValueType.FullName}', requested '{typeof(TTarget).FullName}'.");
    }

    /// <summary>将外部输入值冻结为隔离内部表示。</summary>
    internal abstract object? FreezeUntyped(object? value);

    /// <summary>将内部冻结表示物化为可安全交付外部的独立值。</summary>
    internal abstract object? MaterializeUntyped(object? stored);
}

/// <summary>
/// 强类型值槽位隔离器，执行直接不可变校验或编解码器防御性字节拷贝。
/// </summary>
/// <typeparam name="T">受隔离保护的值或对象类型。</typeparam>
internal sealed class ValueSlotIsolation<T> : ValueSlotIsolation
{
    private readonly IValueCodec<T>? _codec;
    private readonly bool _allowNull;
    private readonly ValueStorageMode _storageMode;

    internal ValueSlotIsolation(IValueCodec<T>? codec, bool allowNull)
    {
        if (codec is null)
        {
            DirectValueSafety.ValidateOrThrow(typeof(T));
            _storageMode = ValueStorageMode.Direct;
        }
        else
        {
            _storageMode = ValueStorageMode.Codec;
        }

        _codec = codec;
        _allowNull = allowNull;
    }

    internal override Type ValueType => typeof(T);

    internal override ValueStorageMode StorageMode => _storageMode;

    internal override bool AllowNull => _allowNull;

    internal override object? FreezeUntyped(object? value)
    {
        if (value is null)
        {
            return Freeze(default!);
        }

        if (value is not T typed)
        {
            throw new InvalidOperationException(
                $"Value type mismatch: expected '{typeof(T).FullName}', got '{value.GetType().FullName}'.");
        }

        return Freeze(typed);
    }

    internal override object? MaterializeUntyped(object? stored) => Materialize(stored);

    /// <summary>
    /// 冻结输入值；若使用编解码模式，对返回的字节数组执行防御性拷贝以切断外部引用。
    /// </summary>
    internal object? Freeze(T value)
    {
        if (value is null)
        {
            if (!_allowNull)
            {
                throw new InvalidOperationException(
                    $"Null value is not allowed for isolated slot of type '{typeof(T).FullName}'.");
            }

            return null;
        }

        if (_codec is null)
        {
            return value;
        }

        // 1. 先调用可信编解码器生成字节载荷；必须校验返回数组非空，避免后续物化歧义。
        var encoded = _codec.Encode(value);
        if (encoded is null)
        {
            throw new InvalidOperationException(
                $"IValueCodec<{typeof(T).Name}>.Encode returned null for a non-null value.");
        }

        // 2. 立即分配并复制独立字节数组，防止编解码器内部保留或后续修改同一 byte[] 引用污染权威根。
        var isolatedCopy = new byte[encoded.Length];
        Buffer.BlockCopy(encoded, 0, isolatedCopy, 0, encoded.Length);
        return isolatedCopy;
    }

    /// <summary>
    /// 将已冻结的内部表示物化为全新隔离值。
    /// </summary>
    internal T Materialize(object? stored)
    {
        if (stored is null)
        {
            if (!_allowNull)
            {
                throw new InvalidOperationException(
                    $"Stored isolated slot of type '{typeof(T).FullName}' unexpectedly resolved to null.");
            }

            return default!;
        }

        if (_codec is null)
        {
            return (T)stored;
        }

        // 3. 以 ReadOnlySpan<byte> 只读视图传递给解码器，避免解码器直接持有或篡改内部存储字节数组。
        var bytes = (byte[])stored;
        var decoded = _codec.Decode(bytes.AsSpan());
        if (decoded is null && !_allowNull)
        {
            throw new InvalidOperationException(
                $"IValueCodec<{typeof(T).Name}>.Decode returned null when null is not allowed.");
        }

        return decoded;
    }
}
