// ============================================================================
// 模块分层：Layer 2D - 世界时间推进编排接口层 (Avls.Kernel.Events.Ticking)
// 文件职责：定义微内核模拟世界时间单步推进驱动器契约 (IWorldTickDriver)，将动态时间步
//           编排职责从顶层静态门面容器 (EventKernelSubsystem) 中彻底剥离，为后续接入
//           持久化定时器扫描与停机时间差三级追帧恢复 (GapRecoveryPolicy) 预留纯净演进点。
// ============================================================================

namespace Avls.Kernel.Events.Ticking;

/// <summary>
/// 定义微内核模拟世界时间单步推进驱动器契约：负责按严格因果顺序协调手动时钟对齐、
/// 全局后台脉冲事实广播（<c>kernel.world.tick</c>）与活跃持续进程槽（Span）推进。
/// </summary>
/// <remarks>
/// <para>职责边界与演进定位：</para>
/// <list type="bullet">
///   <item><description>面向宿主后台脉冲调度器（如 <c>PeriodicTimer</c> 循环）与确定性集成测试暴露窄接口，无需持有完整的 <c>EventKernelSubsystem</c> 聚合根。</description></item>
///   <item><description>保证并发调用时的单步原子串行性，杜绝多线程并发跳帧导致时钟刻度与持续进程累积进度错位。</description></item>
/// </list>
/// </remarks>
public interface IWorldTickDriver
{
    /// <summary>
    /// 获取自驱动器启动以来已成功执行完毕的非零世界时间步推进总次数。
    /// </summary>
    long CompletedTickCount { get; }

    /// <summary>
    /// 获取自驱动器启动以来累计向前推进的模拟世界总分钟数。
    /// </summary>
    double TotalAdvancedSimMinutes { get; }

    /// <summary>
    /// 将模拟世界向前原子推进指定的分钟步长：
    /// <list type="number">
    ///   <item><description>若底层时钟为可控 <see cref="Avls.Kernel.Common.ManualSimulationClock"/>，先行调用 <c>Advance</c> 拨快对齐时钟；</description></item>
    ///   <item><description>在事实总线上广播静默级 <see cref="Avls.Kernel.Events.Contracts.KernelTopics.WorldTick"/> 事件（携带 <c>"delta_minutes"</c> 载荷），驱动各插件后台算术演化；</description></item>
    ///   <item><description>调用 <see cref="Avls.Kernel.Events.Spans.ISpanManager.AdvanceTimeAsync"/> 结算周期脉冲及自然到期的持续进程完成唤醒。</description></item>
    /// </list>
    /// </summary>
    /// <param name="deltaMinutes">本次向前推进的正向模拟分钟数（默认 <c>1.0</c> 分钟；传入 <c>0.0</c> 时幂等直接返回）。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>表示本次世界时钟步进、全局脉冲广播与持续进程推进全部完成的异步任务。</returns>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="deltaMinutes"/> 小于零、为 <see cref="double.NaN"/> 或无穷大时抛出。</exception>
    /// <exception cref="ObjectDisposedException">当驱动器实例已被销毁释放时抛出。</exception>
    Task TickWorldAsync(double deltaMinutes = 1.0, CancellationToken cancellationToken = default);
}
