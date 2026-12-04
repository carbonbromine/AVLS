// ============================================================================
// 模块分层：Layer 1 - State（Avls.Kernel.State）
// 文件职责：定义仅限内核内部使用的深度不可变审计标记特性 KernelProvenImmutableAttribute，
//           用于标识经人工审计且仅包含私有不可变作用域令牌与不可变值字段的内核身份值类型。
//           本特性不对外开放，外部类型不得借此绕过 DirectValueSafety 的递归结构证明。
// ============================================================================

namespace Avls.Kernel.State;

/// <summary>
/// 标记经过内核审计、满足深度不可变契约的内部或公开内核只读值类型。
/// </summary>
/// <remarks>
/// 仅限包含不可变标量字段及内核私有 <see cref="RuntimeScopeToken"/> 的只读值类型使用；
/// 禁止标注在任何可能持有可变引用、数组、委托或外部接口的类型上。
/// </remarks>
[AttributeUsage(AttributeTargets.Struct, Inherited = false, AllowMultiple = false)]
internal sealed class KernelProvenImmutableAttribute : Attribute
{
}
