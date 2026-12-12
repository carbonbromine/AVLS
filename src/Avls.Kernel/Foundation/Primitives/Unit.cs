// ============================================================================
// 模块分层：K0 - Foundation.Primitives（Avls.Kernel.Foundation.Primitives）
// 文件职责：定义内部单位值 Unit，供无返回值控制回调复用同一帧管理逻辑。
// ============================================================================

namespace Avls.Kernel.Foundation.Primitives;

/// <summary>
/// 供演化和末端协调的内部控制回调复用泛型帧切换流程。
/// </summary>
/// <remarks>
/// <see cref="Unit"/> 仅有一个合法取值 <see cref="Value"/>（等价于 <c>default(Unit)</c>），
/// 不充当业务返回值。所有事务返回值仍须显式提供 <see cref="EncodedValue"/>。
/// </remarks>
internal readonly record struct Unit : IComparable<Unit>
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
