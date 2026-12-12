// ============================================================================
// 模块分层：K0 - Foundation.State（Avls.Kernel.Foundation.State）
// 文件职责：定义只读权威状态观察接口 IReadOnlyStateView，供外部快照、纯预测器与
//           纯最终约束视图共享统一且无写能力的读取契约。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;

namespace Avls.Kernel.Foundation.State;

/// <summary>
/// 表示权威状态的纯只读隔离视图，不包含任何状态写入、工作安排或事务触发能力。
/// </summary>
/// <remarks>
/// 通过本接口读取的不可变编码值可安全共享；
/// 若底层视图绑定了作用域/线程生命周期限制（如预测视图或最终约束视图），
/// 在其失效后或跨线程调用将立即抛出异常并标记故障。
/// </remarks>
public interface IReadOnlyStateView
{
    /// <summary>
    /// 获取当前视图所属运行实例的诊断标识。
    /// </summary>
    RuntimeId RuntimeId { get; }

    /// <summary>
    /// 获取当前视图对应的逻辑时刻 <c>Now</c>。
    /// </summary>
    LogicalInstant Now { get; }

    /// <summary>
    /// 获取当前视图对应的提交版本号（对于草稿视图，可能表示当前拟提交版本或基线版本）。
    /// </summary>
    Revision Revision { get; }

    /// <summary>
    /// 读取指定状态槽位的隔离值。
    /// </summary>
    /// <param name="key">目标状态键，必须属于同一运行实例且当前读取方拥有读权限。</param>
    /// <returns>经过隔离保护的状态值。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="key"/> 未初始化或属于其他运行实例时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当读取者既非状态所有者又无显式读权时抛出。</exception>
    /// <exception cref="InvalidOperationException">当视图已失效、跨线程访问时抛出。</exception>
    EncodedValue Read(StateHandle key);

    /// <summary>
    /// 尝试读取指定状态槽位的隔离值。
    /// </summary>
    /// <param name="key">目标状态键。</param>
    /// <param name="value">读取成功时输出隔离后的状态值。</param>
    /// <returns>若槽位存在有效值则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="key"/> 未初始化或属于其他运行实例时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前读取方无权读取该槽位时抛出。</exception>
    /// <exception cref="InvalidOperationException">当视图已失效、跨线程访问时抛出。</exception>
    bool TryRead(StateHandle key, out EncodedValue value);

    /// <summary>
    /// 尝试读取指定状态槽位的隔离值及其最后写入提交版本号。
    /// </summary>
    /// <param name="key">目标状态键。</param>
    /// <param name="value">读取成功时输出隔离后的状态值。</param>
    /// <param name="lastWriteRevision">读取成功时输出最近一次写入该槽位的提交版本。</param>
    /// <returns>若槽位存在有效值则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="key"/> 未初始化或属于其他运行实例时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前读取方无权读取该槽位时抛出。</exception>
    /// <exception cref="InvalidOperationException">当视图已失效、跨线程访问时抛出。</exception>
    bool TryRead(StateHandle key, out EncodedValue value, out Revision lastWriteRevision);

    /// <summary>
    /// 获取指定状态槽位最近一次写入时的提交版本号。
    /// </summary>
    /// <param name="key">目标状态键。</param>
    /// <returns>最近写入版本号（若自初始装配后未曾修改则返回 <see cref="Revision.Zero"/>）。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="key"/> 未初始化或属于其他运行实例时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前读取方无权读取该槽位时抛出。</exception>
    /// <exception cref="InvalidOperationException">当视图已失效或跨线程访问时抛出。</exception>
    Revision GetLastWriteRevision(StateHandle key);

    /// <summary>检查当前身份对给定句柄的读权，不返回状态值。</summary>
    /// <param name="key">本运行实例已注册的状态句柄。</param>
    /// <returns>自有、显式获准或可信全局视图返回真，未授权返回假。</returns>
    /// <exception cref="ArgumentException">句柄无效或跨实例。</exception>
    /// <exception cref="InvalidOperationException">只读回调已过期或跨线程访问。</exception>
    bool CanRead(StateHandle key);

    /// <summary>报告只读协议失败。受限回调会先记录故障，脱离执行的只读快照只抛出异常。</summary>
    /// <param name="message">不含载荷或敏感数据的简短说明。</param>
    /// <exception cref="InvalidOperationException">始终抛出，业务代码捕获异常不能清除回调的违规标记。</exception>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    void FailProtocol(string message) => throw new InvalidOperationException(message);
}
