// ============================================================================
// 模块分层：K0 - Foundation.Primitives（Avls.Kernel.Foundation.Primitives）
// 文件职责：声明内部不可变标记特性 KernelProvenImmutableAttribute，用于显式标注
//           已验证为深度不可变的内核基础值类型，供状态隔离白名单识别。
// ============================================================================

namespace Avls.Kernel.Foundation.Primitives;

/// <summary>
/// 标记已在编译期与代码审查中确认深度不可变的内核内部或公共值类型。
/// </summary>
/// <remarks>
/// 仅限受控的内核原语使用；外部领域类型不得伪造此标记以绕过状态隔离策略。
/// </remarks>
[AttributeUsage(AttributeTargets.Struct | AttributeTargets.Class, Inherited = false)]
internal sealed class KernelProvenImmutableAttribute : Attribute
{
}
