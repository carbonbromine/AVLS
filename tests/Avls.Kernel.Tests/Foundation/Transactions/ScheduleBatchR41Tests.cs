// ============================================================================
// 模块分层：Test - Kernel Foundation.Transactions（Avls.Kernel.Tests.Foundation.Transactions）
// 文件职责：以真实驱动验证 R4.1 C01–C03 的容量、全批预检、取消证据和身份隔离。
//           仅计数溢出采用可控的会话与签发器，直接检查失败时未被替换的草稿。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;
using static Avls.Kernel.Tests.Foundation.Primitives.BinaryFixture;

namespace Avls.Kernel.Tests.Foundation.Transactions;

/// <summary>覆盖事务内调度与取消的原子性、严格授权和不可复用身份。</summary>
public sealed class ScheduleBatchR41Tests
{
    private static readonly NamespaceId Ns = new("batch");

    /// <summary>区分父工作未接纳、父工作正常处理子批容量失败和完整接受，验证父工作占用已在草稿释放。</summary>
    /// <param name="existing">已有未来工作的数量，总容量使用默认 4096。</param>
    [Theory]
    [InlineData(4094)]
    [InlineData(4095)]
    [InlineData(4096)]
    public void C01_ParentAdmissionAndDraftCapacityAreDistinct(int existing)
    {
        var b = new KernelRuntimeBuilder();
        var owner = b.RegisterOwner(Ns, new("owner"));
        var calls = new List<int>();
        var child = b.RegisterTransaction(owner, Ns, new("child"), (_, x) =>
        {
            calls.Add(x.AsInt());
            return x;
        }, TransactionPermissions.Schedulable, RequiredInt);
        ScheduleBatchReceipt? batch = null;
        int[]? dueCounts = null;
        var parent = b.RegisterTransaction(owner, Ns, new("parent"), (ctx, x) =>
        {
            batch = ctx.TryScheduleBatch(new(child, EncodeInt(1), new(1)), new(child, EncodeInt(2), new(1)));
            // 同一草稿含大量未来条目。诊断必须包含精确命中时刻的全部任务，并立即截断未来前缀。
            var index = ctx.Session.Draft.CurrentPendingWork;
            dueCounts = [index.CountDue(new(0)), index.CountDue(new(1)), index.CountDue(new(99)), index.CountDue(new(100))];
            return x;
        }, TransactionPermissions.ExternalExecutable, RequiredInt);
        using var rt = b.Build();
        var client = rt.CreateClient(owner);
        for (int i = 0; i < existing; i++)
            Assert.Equal(AdmissionStatus.Accepted, rt.Schedule(client, child, EncodeInt(0), new(100)).Status);

        var receipt = rt.Execute(client, parent, EncodeInt(5));
        var pending = rt.GetPendingWorkSnapshot();
        Assert.Equal(RuntimeStatus.Running, rt.Status);
        if (existing == 4096)
        {
            Assert.Equal(ExecuteStatus.BudgetExhausted, receipt.Status);
            Assert.Null(receipt.WorkId);
            Assert.Null(batch);
            Assert.Equal(existing, pending.Count);
            return;
        }

        Assert.Equal(ExecuteStatus.Committed, receipt.Status);
        Assert.NotNull(batch);
        Assert.NotNull(dueCounts);
        if (existing == 4094)
        {
            Assert.Equal(ScheduleBatchStatus.Accepted, batch.Status);
            Assert.Equal(4096, pending.Count);
            Assert.Equal([0, 2, 2, 4096], dueCounts);
            Assert.Equal(batch.WorkIds, pending.Take(2).Select(e => e.Id));
            Assert.All(pending.Take(2), e =>
            {
                Assert.Equal(receipt.WorkId, e.CauseWorkId);
                Assert.Equal(CallerPrincipal.FromOwner(owner), e.Issuer.Principal);
                Assert.Equal(CallerPrincipal.FromOwner(owner), e.Issuer.Origin);
            });
            Assert.Equal(existing + 2, pending[0].OrderSequence);
            Assert.Equal(existing + 3, pending[1].OrderSequence);
            Assert.Equal(ExecutionStopReason.Completed, rt.AdvanceTo(new(1)).StopReason);
            Assert.Equal([1, 2], calls);
            Assert.Equal(existing, rt.GetPendingWorkSnapshot().Count);
        }
        else
        {
            Assert.Equal(ScheduleBatchStatus.CapacityExceeded, batch.Status);
            Assert.Equal([0, 0, 0, existing], dueCounts);
            Assert.Empty(batch.WorkIds);
            Assert.Equal(existing, pending.Count);
            var next = rt.Schedule(client, child, EncodeInt(3), new(1));
            Assert.Equal(receipt.WorkId!.Value.IssuanceSerial + 1, next.WorkId!.Value.IssuanceSerial);
            Assert.Equal(existing + 2, rt.GetPendingWorkSnapshot()[0].OrderSequence);
            Assert.Equal(ExecutionStopReason.Completed, rt.AdvanceTo(new(1)).StopReason);
            Assert.Equal([3], calls);
        }
    }

    /// <summary>不可用和容量不足不能掩盖后续协议失败，调用者捕获异常后也不能提交任何部分草稿。</summary>
    /// <param name="failure">覆盖动态不可用、格式错误、越权、非法时间、策略越权、伪造句柄和批次边界。</param>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void C01_ProtocolErrorsTakePrecedenceOverNormalFailures(int failure)
    {
        var b = new KernelRuntimeBuilder(new() { MaxPendingWork = 1 });
        var owner = b.RegisterOwner(Ns, new("owner"));
        var other = b.RegisterOwner(Ns, new("other"));
        var key = b.RegisterState(owner, new("value"), EncodeInt(0), IntegerState);
        var closed = b.RegisterTransaction(owner, Ns, new("closed"), (_, x) => x,
            TransactionPermissions.Schedulable, RequiredInt);
        b.Export(closed, new(Availability: (_, _) => false));
        var hidden = b.RegisterTransaction(other, Ns, new("private"), (_, x) => x,
            TransactionPermissions.Schedulable, RequiredInt);
        bool caught = false;
        ScheduleBatchReceipt? batch = null;
        var parent = b.RegisterTransaction(owner, Ns, new("parent"), (ctx, x) =>
        {
            ctx.Write(key, x);
            var second = new ScheduleRequest(closed, x, new(2));
            var last = failure switch
            {
                1 => second with { Args = EncodedValue.CopyFrom([]) },
                2 => second with { Handle = hidden },
                3 => second with { DueAt = LogicalInstant.Zero },
                4 => second with { Handle = hidden, RejectionPolicyOverride = RejectionPolicy.Consumable },
                5 => second with { Handle = default },
                6 => second with { RejectionPolicyOverride = (RejectionPolicy)73 },
                _ => second
            };
            try
            {
                batch = failure switch
                {
                    7 => ctx.TryScheduleBatch(),
                    8 => ctx.TryScheduleBatch(new ScheduleRequest[TransactionContext.MaxScheduleBatchSize + 1]),
                    _ => ctx.TryScheduleBatch(new(closed, x, new(2)), last)
                };
            }
            catch (Exception ex) when (ex is ArgumentException or UnauthorizedAccessException) { caught = true; }
            return x;
        }, TransactionPermissions.ExternalExecutable, ConsumableInt);
        using var rt = b.Build();
        Assert.Equal(ExecutionStopReason.Completed, rt.AdvanceTo(new(1)).StopReason);
        var result = rt.Execute(rt.CreateClient(owner), parent, EncodeInt(9));
        if (failure == 0)
        {
            Assert.Equal(ExecuteStatus.Committed, result.Status);
            Assert.Equal(ScheduleBatchStatus.NotAvailable, batch!.Status);
            Assert.Empty(batch.WorkIds);
            Assert.Equal(9, rt.GetSnapshot().Read(key).AsInt());
            Assert.Empty(rt.GetPendingWorkSnapshot());
        }
        else
        {
            Assert.True(caught);
            Assert.Equal(ExecuteStatus.Faulted, result.Status);
            Assert.Equal(0, rt.GetSnapshot().Read(key).AsInt());
            Assert.Equal(result.WorkId, Assert.Single(rt.GetPendingWorkSnapshot()).Id);
        }
    }

    /// <summary>首条动态验证修改调用方数组不能替换已冻结的后续参数，父根拒绝后也不会复用签发号。</summary>
    [Fact]
    public void C01_C02_BatchIsFrozenBeforeCallbacksAndRejectedIdsAreNeverReused()
    {
        var b = new KernelRuntimeBuilder();
        var owner = b.RegisterOwner(Ns, new("owner"));
        var calls = new List<int>();
        ScheduleRequest[] requests = new ScheduleRequest[2];
        var child = b.RegisterTransaction(owner, Ns, new("child"), (_, x) =>
        {
            calls.Add(x.AsInt());
            return x;
        }, TransactionPermissions.Schedulable, RequiredInt);
        b.Export(child, new(Availability: (_, _) =>
        {
            requests[1] = requests[1] with { Args = EncodeInt(99) };
            return true;
        }));
        ScheduleBatchReceipt? batch = null;
        var parent = b.RegisterTransaction(owner, Ns, new("parent"), (ctx, x) =>
        {
            requests[0] = new(child, EncodeInt(1), new(1));
            requests[1] = new(child, EncodeInt(2), new(1));
            batch = ctx.TryScheduleBatch(requests);
            if (x.AsInt() == 0) ctx.Reject("no", "撤回");
            return x;
        }, TransactionPermissions.ExternalExecutable, ConsumableInt);
        using var rt = b.Build();
        var client = rt.CreateClient(owner);
        Assert.Equal(ExecuteStatus.Rejected, rt.Execute(client, parent, EncodeInt(0)).Status);
        var rolledBack = batch!.WorkIds[1];
        Assert.Empty(rt.GetPendingWorkSnapshot());
        var next = rt.Execute(client, parent, EncodeInt(1));
        Assert.Equal(ExecuteStatus.Committed, next.Status);
        Assert.Equal(rolledBack.IssuanceSerial + 1, next.WorkId!.Value.IssuanceSerial);
        Assert.Equal(3, rt.GetPendingWorkSnapshot()[0].OrderSequence);
        Assert.Equal(ExecutionStopReason.Completed, rt.AdvanceTo(new(1)).StopReason);
        Assert.Equal([1, 2], calls);
    }

    /// <summary>取消明细与父事务一起提交，重复、回滚及先排后撤都不留下虚假结算证据。</summary>
    [Fact]
    public void C02_CancelEvidenceUsesOnlyCommittedBeforeRootWork()
    {
        var b = new KernelRuntimeBuilder();
        var owner = b.RegisterOwner(Ns, new("owner"));
        var child = b.RegisterTransaction(owner, Ns, new("child"), (_, x) => x,
            TransactionPermissions.Schedulable, RequiredInt);
        WorkId first = default;
        WorkId second = default;
        var parent = b.RegisterTransaction(owner, Ns, new("parent"), (ctx, x) =>
        {
            bool removed = ctx.Cancel(second) && !ctx.Cancel(second) && ctx.Cancel(first);
            var transient = ctx.Schedule(child, x, new(3));
            if (!ctx.Cancel(transient)) ctx.FailProtocol("暂定任务应当可撤销。");
            if (x.AsInt() == 0) ctx.Reject("no", "撤回");
            return EncodeInt(removed ? 1 : 0);
        }, TransactionPermissions.ExternalExecutable, ConsumableInt);
        using var rt = b.Build();
        var client = rt.CreateClient(owner);
        first = rt.Schedule(client, child, EncodeInt(1), new(5)).WorkId!.Value;
        second = rt.Schedule(client, child, EncodeInt(2), new(5)).WorkId!.Value;
        var rejected = rt.Execute(client, parent, EncodeInt(0));
        Assert.Equal(ExecuteStatus.Rejected, rejected.Status);
        Assert.Equal([first, second], rt.GetPendingWorkSnapshot().Select(e => e.Id));
        Assert.Empty(Assert.Single(rt.ReadCommitHistory(rejected.SettlementRevision).Commits).CancelledWork);
        var accepted = rt.Execute(client, parent, EncodeInt(1));
        Assert.Equal(ExecuteStatus.Committed, accepted.Status);
        Assert.Equal(1, accepted.Result!.AsInt());
        Assert.Empty(rt.GetPendingWorkSnapshot());
        var record = Assert.Single(rt.ReadCommitHistory(accepted.SettlementRevision).Commits);
        Assert.Equal([second, first], record.CancelledWork);
        Assert.Throws<NotSupportedException>(() => ((IList<WorkId>)record.CancelledWork).Clear());
        var (revision, _, _, id, _, _, _, _) = record;
        Assert.Equal(accepted.SettlementRevision, revision);
        Assert.Equal(accepted.WorkId, id);
        Assert.Equal(record, record with { });
    }

    /// <summary>跨所有者子帧按当前所有者签发，保留最初调用者和因果号，取消仍按真实签发者或目标授权。</summary>
    /// <param name="who">0 为签发者，1 为目标，2 为无权的原始调用者。</param>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void C03_CancellationDoesNotInheritOriginAuthority(int who)
    {
        var b = new KernelRuntimeBuilder();
        var a = b.RegisterOwner(Ns, new("a"));
        var issuer = b.RegisterOwner(Ns, new("issuer"));
        var target = b.RegisterOwner(Ns, new("target"));
        var child = b.RegisterTransaction(target, Ns, new("child"), (_, x) => x,
            TransactionPermissions.Schedulable, RequiredInt);
        b.Export(child, new());
        b.GrantAccess(child, CallerPrincipal.FromOwner(issuer), CapabilityAccessModes.Schedule);
        string binding = "";
        var inner = b.RegisterTransaction(issuer, Ns, new("inner"), (ctx, x) =>
        {
            var batch = ctx.TryScheduleBatch(new ScheduleRequest(child, x, new(1)));
            binding = ctx.BindReservation(batch.WorkIds[0]);
            return x;
        }, TransactionPermissions.InternalInvokable, RequiredInt);
        b.Export(inner, new());
        b.GrantAccess(inner, CallerPrincipal.FromOwner(a), CapabilityAccessModes.Invoke);
        var start = b.RegisterTransaction(a, Ns, new("start"), (ctx, x) =>
            ctx.Invoke(inner, x).RequiredResult(), TransactionPermissions.ExternalExecutable, RequiredInt);
        var actor = who == 0 ? issuer : who == 1 ? target : a;
        bool denied = false;
        var stop = b.RegisterTransaction(actor, Ns, new("stop"), (ctx, _) =>
        {
            try { return EncodeInt(ctx.CancelReservation(binding) ? 1 : 0); }
            catch (UnauthorizedAccessException) { denied = true; return EncodeInt(0); }
        }, TransactionPermissions.ExternalExecutable, ConsumableInt);
        using var rt = b.Build();
        var entry = rt.Execute(rt.CreateClient(a), start, EncodeInt(7));
        var work = Assert.Single(rt.GetPendingWorkSnapshot());
        Assert.Equal(entry.WorkId, work.CauseWorkId);
        Assert.Equal(CallerPrincipal.FromOwner(issuer), work.Issuer.Principal);
        Assert.Equal(CallerPrincipal.FromOwner(a), work.Issuer.Origin);
        var result = rt.Execute(rt.CreateClient(actor), stop, EncodeInt(0));
        Assert.Equal(who == 2, denied);
        Assert.Equal(denied ? ExecuteStatus.Faulted : ExecuteStatus.Committed, result.Status);
        if (denied) Assert.Contains(rt.GetPendingWorkSnapshot(), e => e.Id == work.Id);
        else Assert.Equal(1, result.Result!.AsInt());
    }

    /// <summary>同一时间边界的多个入口保持独立来源，跨所有者预测再嵌套排期不会把目标误记为发起人。</summary>
    [Fact]
    public void C01_OriginIsPreservedPerBoundaryEntry()
    {
        var b = new KernelRuntimeBuilder();
        var predictor = b.RegisterOwner(Ns, new("predictor"));
        var gate = b.RegisterOwner(Ns, new("gate"));
        var target = b.RegisterOwner(Ns, new("target"));
        var child = b.RegisterTransaction(target, Ns, new("child"), (_, x) => x,
            TransactionPermissions.Schedulable, RequiredInt);
        CallerPrincipal nestedOrigin = default;
        var inner = b.RegisterTransaction(target, Ns, new("inner"), (ctx, x) =>
        {
            nestedOrigin = ctx.Origin;
            ctx.TryScheduleBatch(new ScheduleRequest(child, x, new(5)));
            return x;
        }, TransactionPermissions.InternalInvokable, RequiredInt);
        b.Export(inner, new());
        b.GrantAccess(inner, CallerPrincipal.FromOwner(gate), CapabilityAccessModes.Invoke);
        var action = b.RegisterTransaction(gate, Ns, new("action"), (ctx, x) =>
            ctx.Invoke(inner, x).RequiredResult(), TransactionPermissions.Predictable, ConsumableInt);
        b.Export(action, new());
        b.GrantAccess(action, CallerPrincipal.FromOwner(predictor), CapabilityAccessModes.Predict);
        b.RegisterEvolution(target, (ctx, _) => ctx.Schedule(child, EncodeInt(1), new(5)));
        b.RegisterPrediction(predictor, (_, _, horizon) => [Avls.Kernel.Runtime.Scheduling.PredictionCandidate.Create(
            horizon, action, EncodeInt(2))]);
        using var rt = b.Build();
        Assert.Equal(ExecutionStopReason.Completed, rt.AdvanceTo(new(1)).StopReason);
        var pending = rt.GetPendingWorkSnapshot();
        Assert.Equal(2, pending.Count);
        Assert.Equal(CallerPrincipal.FromOwner(target), pending[0].Issuer.Origin);
        Assert.Equal(CallerPrincipal.FromOwner(predictor), pending[1].Issuer.Origin);
        Assert.Equal(CallerPrincipal.FromOwner(target), pending[1].Issuer.Principal);
        Assert.Equal(CallerPrincipal.FromOwner(predictor), nestedOrigin);
    }

    // 刻意在第二条签发时耗尽序号，观察草稿仍引用原索引。计数只增不减，模拟真实签发器的不可回滚语义。
    private sealed class ExhaustingIssuer(RuntimeScopeToken scope) : IWorkSerialIssuer
    {
        internal int Issued { get; private set; }
        WorkId IWorkSerialIssuer.AllocateWorkId()
        {
            if (Issued == 1) throw new OverflowException("号段已耗尽。");
            return new WorkId(scope, ++Issued);
        }
    }

    /// <summary>预检发现顺序溢出不签号，候选索引构造期间签发溢出不更新草稿，两者均保持投毒。</summary>
    /// <param name="orderOverflow">为真时在预检阶段先触发排序溢出。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void C01_OrderAndIdentityOverflowLeaveNoPartialDraft(bool orderOverflow)
    {
        var scope = new RuntimeScopeToken(RuntimeId.Default);
        var owner = new OwnerId(scope, 1, Ns, new("owner"));
        var registry = new TransactionRegistry(scope);
        var child = registry.Register(owner, Ns, new("child"), (_, x) => x,
            TransactionPermissions.Schedulable, RequiredInt);
        registry.Freeze();
        var state = new StateRegistry(scope).FreezeAndCreateInitialStore();
        var order = orderOverflow ? long.MaxValue - 1 : 0;
        var before = new CommitRoot(scope, LogicalInstant.Zero, Revision.Zero, state,
            PendingWorkIndex.Empty(scope), order, 0, null);
        var issuer = new ExhaustingIssuer(scope);
        var session = new TransactionSession(before, before.Now, issuer, registry, [], 4, 3);
        session.ExecuteInFrame(owner, ctx =>
        {
            var item = new ScheduleRequest(child, EncodeInt(1), new(5));
            Assert.Throws<OverflowException>(() => ctx.TryScheduleBatch(item, item));
        });
        Assert.Equal(orderOverflow ? 0 : 1, issuer.Issued);
        Assert.True(session.IsPoisoned);
        Assert.Same(before.PendingWork, session.Draft.CurrentPendingWork);
        Assert.Equal(order, session.Draft.LastOrderSequence);
    }
}
