// ============================================================================
// 模块分层：Layer 2 - 运行时门面验收测试层 (Avls.Runtime.Tests)
// 文件职责：验证 K0 冻结的 RuntimeCoordinator 与 RuntimeSnapshot 行为：初始、
//           推进、同 instant 无操作、UTC 规范化、倒退拒绝、提交前取消、关闭
//           幂等、旧快照存活及并发可线性化；同时以空宿主覆盖 K-01/A-20。
// ============================================================================

using Avls.Kernel.Hosting;

namespace Avls.Runtime.Tests;

/// <summary>
/// K0 冻结运行时门面的确定性验收测试。
/// </summary>
public sealed class RuntimeCoordinatorTests
{
    /// <summary>
    /// 测试基线时间使用非 UTC 偏移，用于验证构造期即规范化为 UTC。
    /// </summary>
    private static readonly DateTimeOffset InitialTime =
        new(2026, 12, 4, 0, 0, 0, TimeSpan.FromHours(8));

    /// <summary>
    /// 初始快照必须为 revision 0，且时间规范化为 UTC 瞬时。
    /// </summary>
    [Fact]
    public async Task Constructor_ExposesRevisionZeroUtcSnapshot()
    {
        await using var coordinator = new RuntimeCoordinator(InitialTime);

        var snapshot = coordinator.GetSnapshot();

        Assert.Equal(0, snapshot.Revision);
        Assert.Equal(InitialTime.ToUniversalTime(), snapshot.Now);
        Assert.Equal(TimeSpan.Zero, snapshot.Now.Offset);
    }

    /// <summary>
    /// 推进到更晚 instant 必须恰好发布一次新版本。
    /// </summary>
    [Fact]
    public async Task AdvanceTo_LaterInstant_IncrementsRevisionOnce()
    {
        await using var coordinator = new RuntimeCoordinator(InitialTime);
        var target = InitialTime.AddMinutes(30);

        await coordinator.AdvanceToAsync(target);

        var snapshot = coordinator.GetSnapshot();
        Assert.Equal(1, snapshot.Revision);
        Assert.Equal(target.ToUniversalTime(), snapshot.Now);
        Assert.Equal(TimeSpan.Zero, snapshot.Now.Offset);
    }

    /// <summary>
    /// 每次成功推进都只递增一个版本，连续推进不合并、不跳号。
    /// </summary>
    [Fact]
    public async Task AdvanceTo_SequentialInstants_IncrementRevisionPerCommit()
    {
        await using var coordinator = new RuntimeCoordinator(InitialTime);

        await coordinator.AdvanceToAsync(InitialTime.AddMinutes(1));
        await coordinator.AdvanceToAsync(InitialTime.AddMinutes(3));

        var snapshot = coordinator.GetSnapshot();
        Assert.Equal(2, snapshot.Revision);
        Assert.Equal(InitialTime.AddMinutes(3).ToUniversalTime(), snapshot.Now);
    }

    /// <summary>
    /// 同一 instant（即使使用不同 UTC 偏移表达）必须无操作：不递增版本且不替换快照。
    /// </summary>
    [Fact]
    public async Task AdvanceTo_SameInstant_DoesNotPublishNewRevision()
    {
        await using var coordinator = new RuntimeCoordinator(InitialTime);
        var before = coordinator.GetSnapshot();

        await coordinator.AdvanceToAsync(InitialTime.ToUniversalTime());
        await coordinator.AdvanceToAsync(new DateTimeOffset(InitialTime.UtcDateTime));

        var after = coordinator.GetSnapshot();
        Assert.Equal(0, after.Revision);
        Assert.Same(before, after);
        Assert.Equal(before.Now, after.Now);
    }

    /// <summary>
    /// 非 UTC 偏移的目标时间必须按 instant 比较，并在快照中规范化为 UTC。
    /// </summary>
    [Fact]
    public async Task AdvanceTo_NonUtcTarget_NormalizesSnapshotToUtc()
    {
        await using var coordinator = new RuntimeCoordinator(InitialTime);
        var target = new DateTimeOffset(2026, 12, 4, 3, 0, 0, TimeSpan.FromHours(5));

        await coordinator.AdvanceToAsync(target);

        var snapshot = coordinator.GetSnapshot();
        Assert.Equal(TimeSpan.Zero, snapshot.Now.Offset);
        Assert.Equal(target.UtcDateTime, snapshot.Now.UtcDateTime);
    }

    /// <summary>
    /// 倒退必须被拒绝，且不改变版本或时间。
    /// </summary>
    [Fact]
    public async Task AdvanceTo_BackwardInstant_ThrowsAndKeepsSnapshot()
    {
        await using var coordinator = new RuntimeCoordinator(InitialTime);
        var before = coordinator.GetSnapshot();

        var exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            async () => await coordinator.AdvanceToAsync(InitialTime.AddTicks(-1)));

        Assert.Equal("target", exception.ParamName);
        var after = coordinator.GetSnapshot();
        Assert.Equal(0, after.Revision);
        Assert.Equal(before.Now, after.Now);
    }

    /// <summary>
    /// 提交前已取消必须抛 <see cref="OperationCanceledException"/>，且不提交版本；随后未取消的推进仍可成功。
    /// </summary>
    [Fact]
    public async Task AdvanceTo_CanceledBeforeCommit_ThrowsAndDoesNotAdvance()
    {
        await using var coordinator = new RuntimeCoordinator(InitialTime);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await coordinator.AdvanceToAsync(InitialTime.AddHours(1), cancellation.Token));

        var snapshot = coordinator.GetSnapshot();
        Assert.Equal(0, snapshot.Revision);
        Assert.Equal(InitialTime.ToUniversalTime(), snapshot.Now);

        await coordinator.AdvanceToAsync(InitialTime.AddHours(1));

        var advanced = coordinator.GetSnapshot();
        Assert.Equal(1, advanced.Revision);
        Assert.Equal(InitialTime.AddHours(1).ToUniversalTime(), advanced.Now);
    }

    /// <summary>
    /// 关闭必须幂等；关闭后查询与推进均抛 <see cref="ObjectDisposedException"/>。
    /// </summary>
    [Fact]
    public async Task DisposeAsync_IsIdempotent_AndClosesQueriesAndAdvance()
    {
        await using var coordinator = new RuntimeCoordinator(InitialTime);

        await coordinator.DisposeAsync();
        await coordinator.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => coordinator.GetSnapshot());
        await Assert.ThrowsAsync<ObjectDisposedException>(
            async () => await coordinator.AdvanceToAsync(InitialTime.AddHours(1)));
    }

    /// <summary>
    /// 关闭前取出的旧快照在关闭后仍有效，且内容不被后续推进回写。
    /// </summary>
    [Fact]
    public async Task SnapshotTakenBeforeAdvanceAndDispose_RemainsValid()
    {
        await using var coordinator = new RuntimeCoordinator(InitialTime);
        var old = coordinator.GetSnapshot();

        await coordinator.AdvanceToAsync(InitialTime.AddHours(1));
        await coordinator.DisposeAsync();

        Assert.Equal(0, old.Revision);
        Assert.Equal(InitialTime.ToUniversalTime(), old.Now);
        Assert.Equal(TimeSpan.Zero, old.Now.Offset);
    }

    /// <summary>
    /// 多个并发调用推进到同一 instant 时只允许一次提交，最终恰好一个版本。
    /// </summary>
    [Fact]
    public async Task ConcurrentAdvanceToSameInstant_PublishesExactlyOneRevision()
    {
        await using var coordinator = new RuntimeCoordinator(InitialTime);
        var target = InitialTime.AddHours(1);
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var advances = Enumerable.Range(0, 64)
            .Select(_ => Task.Run(async () =>
            {
                await gate.Task;
                await coordinator.AdvanceToAsync(target);
            }))
            .ToArray();

        gate.SetResult(true);
        await Task.WhenAll(advances);

        var snapshot = coordinator.GetSnapshot();
        Assert.Equal(1, snapshot.Revision);
        Assert.Equal(target.ToUniversalTime(), snapshot.Now);
    }

    /// <summary>
    /// 所有读者都必须观察一次推进中段，而非在调度不巧时只检查最终快照。
    /// </summary>
    [Fact]
    public async Task ConcurrentReaders_ObserveOnlyConsistentPublishedSnapshotPairs()
    {
        const int midpoint = 32;
        const int totalAdvances = 64;
        const int readerCount = 4;
        await using var coordinator = new RuntimeCoordinator(InitialTime);
        var initialUtc = InitialTime.ToUniversalTime();
        var reachedMidpoint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readMidpoint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readCount = 0;

        var readers = Enumerable.Range(0, readerCount).Select(async _ =>
        {
            await reachedMidpoint.Task;
            RuntimeSnapshot middle;
            try
            {
                middle = coordinator.GetSnapshot();
                Assert.Equal(midpoint, middle.Revision);
                Assert.Equal(initialUtc.AddTicks(midpoint), middle.Now);
            }
            finally
            {
                // 某个快照断言失败也不能阻止写者继续并收口。
                if (Interlocked.Increment(ref readCount) == readerCount)
                {
                    readMidpoint.TrySetResult();
                }
            }

            await writerDone.Task;
            var final = coordinator.GetSnapshot();
            Assert.Equal(totalAdvances, final.Revision);
            Assert.Equal(initialUtc.AddTicks(totalAdvances), final.Now);
            Assert.Equal(midpoint, middle.Revision);
            Assert.Equal(initialUtc.AddTicks(midpoint), middle.Now);
        }).ToArray();

        var writer = Task.Run(async () =>
        {
            try
            {
                for (var tick = 1; tick <= totalAdvances; tick++)
                {
                    await coordinator.AdvanceToAsync(initialUtc.AddTicks(tick));
                    if (tick == midpoint)
                    {
                        reachedMidpoint.TrySetResult();
                        await readMidpoint.Task;
                    }
                }
            }
            finally
            {
                // 写者失败时解除两处等待；读者断言与写者异常会正常呈报给测试运行器。
                reachedMidpoint.TrySetResult();
                writerDone.TrySetResult();
            }
        });

        await Task.WhenAll(readers.Append(writer));
    }

    /// <summary>
    /// 关闭优先于取消；仍开放时，取消优先于倒退，也不能被同 instant 无操作遮蔽。
    /// </summary>
    [Fact]
    public async Task AdvanceTo_ClosedCanceledAndBackwardInputs_HaveFrozenPrecedence()
    {
        await using var coordinator = new RuntimeCoordinator(InitialTime);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var before = coordinator.GetSnapshot();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await coordinator.AdvanceToAsync(InitialTime.AddTicks(-1), cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await coordinator.AdvanceToAsync(InitialTime, cancellation.Token));
        Assert.Same(before, coordinator.GetSnapshot());

        await coordinator.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(
            async () => await coordinator.AdvanceToAsync(InitialTime.AddTicks(-1), cancellation.Token));
    }
    /// <summary>
    /// K-01/A-20：零插件、零模型、零时区配置的最小空宿主可以启动、推进逻辑时间并关闭。
    /// </summary>
    [Fact]
    public async Task EmptyKernelHost_CanStartAdvanceAndClose_WithoutDomainOrModel()
    {
        var initialUtc = new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
        await using var coordinator = new RuntimeCoordinator(initialUtc);

        Assert.Equal(0, coordinator.GetSnapshot().Revision);

        await coordinator.AdvanceToAsync(initialUtc.AddMinutes(90));

        var advanced = coordinator.GetSnapshot();
        Assert.Equal(1, advanced.Revision);
        Assert.Equal(initialUtc.AddMinutes(90), advanced.Now);
        Assert.Equal(TimeSpan.Zero, advanced.Now.Offset);

        await coordinator.DisposeAsync();
    }
}
