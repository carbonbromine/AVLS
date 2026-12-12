// ============================================================================
// 模块分层：K0 - Avls.Kernel.Foundation.Primitives
// 文件职责：提供不泄露数组的不可变载荷和纯验证函数契约，内核从不解释字节内容。
// ============================================================================

namespace Avls.Kernel.Foundation.Primitives;

/// <summary>承载单个不可变字节序列，供状态、工作、事务和查询共同使用。</summary>
/// <remarks>
/// 内部数组仅在工厂处分配并私有持有。读取方只能取得副本，故不可变根、队列与回执可安全共享同一值。
/// 长度为零仍然是一个值。内容约束及单值长度上限由注册和接纳边界执行。
/// </remarks>
public sealed class EncodedValue
{
    private readonly byte[] _bytes;

    private EncodedValue(ReadOnlySpan<byte> source) => _bytes = source.ToArray();

    /// <summary>复制调用方缓冲区，返回与源数组生命周期无关的不可变值。</summary>
    /// <param name="source">待复制的字节片段，可为空片段。</param>
    /// <returns>占用与片段长度成正比的独立存储。</returns>
    public static EncodedValue CopyFrom(ReadOnlySpan<byte> source) => new(source);

    /// <summary>获取实际字节数，零表示空序列。</summary>
    public int Length => _bytes.Length;

    /// <summary>向调用方提供可自行修改的数组副本。</summary>
    /// <returns>即使长度为零也返回独立数组，绝不泄露底层引用。</returns>
    public byte[] ToArray() => (byte[])_bytes.Clone();

    /// <summary>复制到调用方提供的空间，避免额外分配临时数组。</summary>
    /// <param name="destination">至少能容纳当前字节序列的连续空间。</param>
    /// <exception cref="ArgumentException">目标空间不足。</exception>
    public void CopyTo(Span<byte> destination) => _bytes.AsSpan().CopyTo(destination);
}

/// <summary>装配期绑定到单一输入、输出或状态槽位的同步纯验证函数。</summary>
/// <remarks>只允许检查给定字节，禁止读取状态、重入运行时或发起外部操作。异常属于协议故障。</remarks>
/// <param name="value">已通过空引用和长度检查的不可变值。</param>
/// <returns>符合绑定契约时为真，否则拒绝该值。</returns>
public delegate bool PayloadValidator(EncodedValue value);

/// <summary>提供显式的无内容限制策略，仍须通过内核统一长度与空引用检查。</summary>
public static class PayloadValidators
{
    /// <summary>用于接受任意非空引用字节序列的原始协议。</summary>
    /// <param name="value">无需解释内容的值。</param>
    /// <returns>非空引用即通过，允许空序列。</returns>
    public static bool AnyBytes(EncodedValue value) => value is not null;
}
