// ============================================================================
// 模块分层：Domain / Conductor（Avls.Life.Conductor）
// 文件职责：让角色与语义服务并行推理，按同刻成员顺序发布原话和解释，隔离服务返回速度。
// ============================================================================

namespace Avls.Life.Conductor;

public sealed partial class MindSession
{
    // 同时到点的人分开推理。宿主提交 Execute 时可能顺带执行更早的同刻排期，
    // 因而只排序结果不够，还要让真正进入宿主的意向和解释各自有确定顺序。
    // 顺位只约束写入。公共资源在后一刻解析完整申请集，哪个人先提交并不授予优先权。
    private sealed class ReplySlot(ReplySlot[] slots, int index)
    {
        private readonly TaskCompletionSource _read = Signal();
        private readonly TaskCompletionSource _submitted = Signal();
        private readonly TaskCompletionSource _finished = Signal();

        private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task BeforeIntent()
        {
            _read.TrySetResult();
            // 所有人的观察和角色决定均已形成，之前的居民均已提交或退出，才可发布本人原话。
            return Task.WhenAll(slots.Select((s, i) => i < index ? s._submitted.Task : s._read.Task));
        }

        internal void Submitted()
        {
            _read.TrySetResult();
            _submitted.TrySetResult();
        }

        internal Task BeforeMeaning() =>
            Task.WhenAll(slots.Select((s, i) => i < index ? s._finished.Task : s._submitted.Task));

        internal void Finish()
        {
            // 无需解释、沿用待解释原句、服务失败或取消都可能跳过一个阶段。
            // 等待者核对所有前驱，跳过中间一人也不会越过仍在工作的更早成员。
            Submitted();
            _finished.TrySetResult();
        }
    }

    private static Task<Cycle[]> DecideTogetherAsync(Due[] ready, CancellationToken cancellation)
    {
        if (ready.Length == 1) return Task.WhenAll(ready[0].Owner.RunOnceAsync(cancellation));

        var slots = new ReplySlot[ready.Length];
        for (int i = 0; i < slots.Length; i++) slots[i] = new(slots, i);
        return Task.WhenAll(ready.Select(Decide));

        async Task<Cycle> Decide(Due choice, int index)
        {
            var slot = slots[index];
            try { return await choice.Owner.RunOnceAsync(cancellation, slot).ConfigureAwait(false); }
            finally { slot.Finish(); }
        }
    }
}
