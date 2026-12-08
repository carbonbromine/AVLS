// ============================================================================
// 模块分层：K0 - Foundation.Primitives（Avls.Kernel.Foundation.Primitives）
// 文件职责：定义零载荷不可变单位值类型 Unit，用于表示无额外返回数据的同步事务结果。
// ============================================================================

namespace Avls.Kernel.Foundation.Primitives;

/// <summary>
/// 表示无额外有效载荷的单位返回类型，供无返回值事务注册签名使用。
/// </summary>
/// <remarks>
/// <see cref="Unit"/> 仅有一个合法取值 <see cref="Value"/>（等价于 <c>default(Unit)</c>），
/// 已标记为深度不可变，可直接跨越事务返回值边界而无需编解码器。
/// </remarks>
[KernelProvenImmutable]
public readonly record struct Unit : IComparable<Unit>
{
    /// <summary>
    /// 获取唯一的单位值，与 <c>default(Unit)</c> 等价。
    /// </summary>
    public static Unit Value => default;

    /// <summary>
    /// 比较当前实例与另一 <see cref="Unit"/> 实例，恒返回 0。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="Unit"/>。</param>
    /// <returns>恒返回 <c>0</c>。</returns>
    public int CompareTo(Unit other) => 0;

    /// <summary>
    /// 返回单位值的固定诊断文本表示。
    /// </summary>
    /// <returns>固定返回 <c>"()"</c>。</returns>
    public override string ToString() => "()";
}
