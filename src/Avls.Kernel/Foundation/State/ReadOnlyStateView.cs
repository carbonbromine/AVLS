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
/// 每次通过本接口读取到的状态值均经过深度不可变或编解码物化隔离；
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
    /// 读取指定强类型状态槽位的隔离值。
    /// </summary>
    /// <typeparam name="T">状态槽位类型。</typeparam>
    /// <param name="key">目标状态键，必须属于同一运行实例且当前读取方拥有读权限。</param>
    /// <returns>经过隔离保护的状态值。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="key"/> 未初始化或属于其他运行实例时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前受限视图对应的所有者不在该槽位读白名单中时抛出。</exception>
    /// <exception cref="InvalidOperationException">当视图已失效、跨线程访问或隔离解码失败时抛出。</exception>
    T Read<T>(StateKey<T> key);

    /// <summary>
    /// 尝试读取指定强类型状态槽位的隔离值。
    /// </summary>
    /// <typeparam name="T">状态槽位类型。</typeparam>
    /// <param name="key">目标状态键。</param>
    /// <param name="value">读取成功时输出隔离后的状态值。</param>
    /// <returns>若槽位存在有效值则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="key"/> 未初始化或属于其他运行实例时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前读取方无权读取该槽位时抛出。</exception>
    /// <exception cref="InvalidOperationException">当视图已失效、跨线程访问或隔离解码失败时抛出。</exception>
    bool TryRead<T>(StateKey<T> key, out T value);

    /// <summary>
    /// 尝试读取指定强类型状态槽位的隔离值及其最后写入提交版本号。
    /// </summary>
    /// <typeparam name="T">状态槽位类型。</typeparam>
    /// <param name="key">目标状态键。</param>
    /// <param name="value">读取成功时输出隔离后的状态值。</param>
    /// <param name="lastWriteRevision">读取成功时输出最近一次写入该槽位的提交版本。</param>
    /// <returns>若槽位存在有效值则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="key"/> 未初始化或属于其他运行实例时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前读取方无权读取该槽位时抛出。</exception>
    /// <exception cref="InvalidOperationException">当视图已失效、跨线程访问或隔离解码失败时抛出。</exception>
    bool TryRead<T>(StateKey<T> key, out T value, out Revision lastWriteRevision);

    /// <summary>
    /// 获取指定状态槽位最近一次写入时的提交版本号。
    /// </summary>
    /// <typeparam name="T">状态槽位类型。</typeparam>
    /// <param name="key">目标状态键。</param>
    /// <returns>最近写入版本号（若自初始装配后未曾修改则返回 <see cref="Revision.Zero"/>）。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="key"/> 未初始化或属于其他运行实例时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前读取方无权读取该槽位时抛出。</exception>
    /// <exception cref="InvalidOperationException">当视图已失效或跨线程访问时抛出。</exception>
    Revision GetLastWriteRevision<T>(StateKey<T> key);
}
