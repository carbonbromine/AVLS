// ============================================================================
// 模块分层：Test - K1 Runtime.Dispatch 单元测试（Avls.Kernel.Tests.Runtime.Dispatch）
// 文件职责：验证 F09 同句柄多实例复用与取消隔离、四类权限标志（ExternalExecutable/
//           InternalInvokable/Schedulable/Predictable）强制校验、Consumable 与 MustSucceed
//           拒绝结算策略、投毒故障覆盖业务拒绝优先级以及 Schedule(dueAt < Now) 投毒防御。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;

using static Avls.Kernel.Tests.Foundation.Primitives.BinaryFixture;

namespace Avls.Kernel.Tests.Runtime.Dispatch;

/// <summary>
/// 针对 <see cref="TransactionRegistry"/>、<see cref="TransactionHandle"/> 与
/// <see cref="DispatchExtensions"/> 的分派、权限及拒绝结算契约测试套件（含 F09）。
/// </summary>
public sealed class DispatchTests
{
    private sealed class WorkSerialIssuer : IWorkSerialIssuer
    {
        private long _serial;

        /// <summary>按给定测试作用域初始化工作号发行器。</summary>
        /// <param name="scope">工作所属实例。</param>
        public WorkSerialIssuer(RuntimeScopeToken scope)
        {
            Scope = scope;
        }

        /// <summary>测试工作号的唯一作用域。</summary>
        public RuntimeScopeToken Scope { get; }

        /// <inheritdoc/>
        public WorkId AllocateWorkId() => new(Scope, checked(++_serial));
    }

    private sealed class PayloadArg
    {
        /// <summary>在多次安排之间被调用方原地修改的增量。</summary>
        public int Delta { get; set; }
    }

    private static (
        RuntimeScopeToken Scope,
        OwnerId OwnerA,
        OwnerId OwnerB,
        OwnerId OwnerC,
        StateRegistry StateReg,
        TransactionRegistry TxReg,
        WorkSerialIssuer Issuer) CreateHarness()
    {
        var scope = new RuntimeScopeToken(new RuntimeId("dispatch.test"));
        var ownerA = new OwnerId(scope, 1, new NamespaceId("ns"), new SymbolName("owner_a"));
        var ownerB = new OwnerId(scope, 2, new NamespaceId("ns"), new SymbolName("owner_b"));
        var ownerC = new OwnerId(scope, 3, new NamespaceId("ns"), new SymbolName("owner_c"));
        return (scope, ownerA, ownerB, ownerC, new StateRegistry(scope), new TransactionRegistry(scope), new WorkSerialIssuer(scope));
    }

    /// <summary>
    /// F09：验证同一 <see cref="TransactionHandle"/> 可携带不同参数反复调度与执行，
    /// 取消其中某个工作实例仅移除该实例，完整保留事务定义、其余兄弟实例及未受影响的签发者/所有者取消权。
    /// </summary>
    [Fact]
    public void F09_SingleHandleMultipleInstances_CancelOnePreservesDefinitionAndSiblings()
    {
        var h = CreateHarness();
        StateHandle accKey = h.StateReg.Register(h.OwnerA, new SymbolName("acc"), EncodeInt(0), IntegerState);

        TransactionHandle addHandle = h.TxReg.Register(
            h.OwnerA,
            new NamespaceId("math"),
            new SymbolName("add_delta"),
            (ctx, arg) =>
            {
                int next = ctx.Read(accKey).AsInt() + arg.AsInt();
                ctx.Write(accKey, EncodeInt(next));
                return EncodeInt(next);
            },
            TransactionPermissions.All,
            RequiredInt);
        h.TxReg.Export(addHandle, new CapabilityExposure(ExportVisibility.RuntimeOwners));

        TransactionHandle orchestrator = h.TxReg.Register(
            h.OwnerB,
            new NamespaceId("orch"),
            new SymbolName("submit_three"),
            (ctx, unused) =>
            {
                var p = new PayloadArg { Delta = 10 };
                _ = ctx.Schedule(addHandle, EncodeInt(p.Delta), ctx.Now + TimeSpan.FromSeconds(1));
                p.Delta = 20;
                _ = ctx.Schedule(addHandle, EncodeInt(p.Delta), ctx.Now + TimeSpan.FromSeconds(2));
                p.Delta = 30;
                _ = ctx.Schedule(addHandle, EncodeInt(p.Delta), ctx.Now + TimeSpan.FromSeconds(3));
                return EncodeInt(0);
            },
            TransactionPermissions.All,
            RequiredInt);

        StateStore store0 = h.StateReg.FreezeAndCreateInitialStore();
        h.TxReg.Freeze();
        var root0 = new CommitRoot(h.Scope, new LogicalInstant(100), Revision.Zero, store0, PendingWorkIndex.Empty(h.Scope), 0, 0, null);

        // 1. 安排 3 个实例（使用同一个 mutable PayloadArg 修改后依次传入，验证参数冻结隔离）。
        var sSchedule = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16);
        sSchedule.ExecuteInFrame(h.OwnerB, ctx => ctx.Invoke(orchestrator, EncodeInt(1)));
        SessionFinalizeResult scheduledRes = sSchedule.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, false);
        Assert.Equal(TransactionOutcome.Committed, scheduledRes.Outcome);

        var items = scheduledRes.NewRoot.PendingWork.SnapshotDescriptors();
        Assert.Equal(3, items.Count);
        WorkId w1 = items[0].Id;
        WorkId w2 = items[1].Id;
        WorkId w3 = items[2].Id;
        Assert.NotEqual(w1, w2);
        Assert.NotEqual(w2, w3);

        // 2. 非签发者也非目标所有者的第三方 OwnerC 尝试取消 w2 必须投毒并抛出 UnauthorizedAccessException。
        var sUnauthCancel = new TransactionSession(scheduledRes.NewRoot, scheduledRes.NewRoot.Now, h.Issuer, h.TxReg, [], 64, 16);
        sUnauthCancel.ExecuteInFrame(h.OwnerC, ctx => Assert.Throws<UnauthorizedAccessException>(() => ctx.Cancel(w2)));
        Assert.True(sUnauthCancel.IsPoisoned);

        // 3. 签发者 OwnerB 取消中间工作 w2，其余兄弟 w1 与 w3 完整保留，且句柄仍可用于第 4 次即时执行。
        var sCancel = new TransactionSession(scheduledRes.NewRoot, scheduledRes.NewRoot.Now, h.Issuer, h.TxReg, [], 64, 16);
        bool cancelled = false;
        sCancel.ExecuteInFrame(h.OwnerB, ctx => cancelled = ctx.Cancel(w2));
        Assert.True(cancelled);
        SessionFinalizeResult cancelRes = sCancel.FinalizeRoot(CommitSource.Cancel, w2, addHandle, RejectionPolicy.MustSucceed, false);
        Assert.Equal(TransactionOutcome.Committed, cancelRes.Outcome);
        Assert.Equal(2, cancelRes.NewRoot.PendingWork.Count);
        Assert.True(cancelRes.NewRoot.PendingWork.TryGet(w1, out PendingWorkEntry? entry1));
        Assert.True(cancelRes.NewRoot.PendingWork.TryGet(w3, out PendingWorkEntry? entry3));

        // 4. 依次执行保留下来的 w1 (+10)、w3 (+30) 与同一句柄第 4 次执行 (+40)，验证总结果 = 80。
        Assert.True(h.TxReg.TryAuthorize(CallerPrincipal.FromOwner(h.OwnerB), addHandle, CapabilityAccessModes.Schedule, out _));
        Assert.True(addHandle.IsValid);

        CommitRoot currentRoot = cancelRes.NewRoot;
        foreach (PendingWorkEntry entry in new[] { entry1!, entry3! })
        {
            Assert.True(currentRoot.PendingWork.TryRemove(entry.Id, out _, out PendingWorkIndex afterDeque));
            var execSession = new TransactionSession(currentRoot, currentRoot.Now, h.Issuer, h.TxReg, [], 64, 16, entry.Id, afterDeque);
            h.TxReg.ExecuteInSession(execSession, entry.Issuer.Principal, entry.Transaction, entry.Args);
            SessionFinalizeResult execRes = execSession.FinalizeRoot(CommitSource.ScheduledWork, entry.Id, entry.Transaction, entry.RejectionPolicy, true);
            Assert.Equal(TransactionOutcome.Committed, execRes.Outcome);
            currentRoot = execRes.NewRoot;
        }

        // 第 4 次直接复用同一句柄执行 (+40)。
        var ownerAPrincipal = CallerPrincipal.FromOwner(h.OwnerA);
        Assert.True(h.TxReg.TryAuthorize(ownerAPrincipal, addHandle, CapabilityAccessModes.Execute, out _));
        Assert.True(h.TxReg.ValidateInput(addHandle, EncodeInt(40), null));
        var s4 = new TransactionSession(currentRoot, currentRoot.Now, h.Issuer, h.TxReg, [], 64, 16);
        var res4 = h.TxReg.ExecuteInSession(s4, ownerAPrincipal, addHandle, EncodeInt(40)).AsInt();
        SessionFinalizeResult final4 = s4.FinalizeRoot(CommitSource.Execute, null, addHandle, RejectionPolicy.MustSucceed, true);
        Assert.Equal(TransactionOutcome.Committed, final4.Outcome);
        Assert.Equal(80, res4);
        Assert.Equal(80, final4.NewRoot.CreateSnapshot().Read(accKey).AsInt());
    }

    /// <summary>
    /// 验证四类入口权限标志、注册防重、冻结后拒绝注册及非法句柄/非法模式校验。
    /// </summary>
    [Fact]
    public void DispatchPermissionsAndRegistryGuards_ShouldEnforceExactPermissionsAndSignatures()
    {
        var h = CreateHarness();
        NamespaceId ns = new("perm");

        TransactionHandle execOnly = h.TxReg.Register(h.OwnerA, ns, new SymbolName("exec_only"), (_, x) => x, TransactionPermissions.ExternalExecutable, RequiredInt);
        TransactionHandle invokeOnly = h.TxReg.Register(h.OwnerA, ns, new SymbolName("invoke_only"), (_, x) => x, TransactionPermissions.InternalInvokable, RequiredInt);
        TransactionHandle schedOnly = h.TxReg.Register(h.OwnerA, ns, new SymbolName("sched_only"), (_, x) => x, TransactionPermissions.Schedulable, RequiredInt);
        TransactionHandle predOnly = h.TxReg.Register(h.OwnerA, ns, new SymbolName("pred_only"), (_, x) => x, TransactionPermissions.Predictable, RequiredInt);

        // 1. 重复 (Owner, Namespace, Name) 注册抛 InvalidOperationException；缺少强制验证器抛 ArgumentNullException。
        Assert.Throws<InvalidOperationException>(() =>
            h.TxReg.Register(h.OwnerA, ns, new SymbolName("exec_only"), (_, x) => x, TransactionPermissions.All, RequiredInt));
        Assert.Throws<ArgumentNullException>(() =>
            h.TxReg.Register(h.OwnerA, ns, new SymbolName("unsafe_arg"), (_, x) => x, TransactionPermissions.All,
                new(RejectionPolicy.MustSucceed, default!, FourBytes)));
        Assert.Throws<ArgumentNullException>(() =>
            h.TxReg.Register(h.OwnerA, ns, new SymbolName("unsafe_ret"), (_, x) => x, TransactionPermissions.All,
                new(RejectionPolicy.MustSucceed, FourBytes, default!)));

        StateStore store0 = h.StateReg.FreezeAndCreateInitialStore();
        h.TxReg.Freeze();

        Assert.Throws<InvalidOperationException>(() =>
            h.TxReg.Register(h.OwnerA, ns, new SymbolName("late"), (_, x) => x, TransactionPermissions.All, RequiredInt));

        // 2. 校验 ExternalExecutable 与 Predictable。
        var ownerAPrincipal = CallerPrincipal.FromOwner(h.OwnerA);
        Assert.True(h.TxReg.TryAuthorize(ownerAPrincipal, execOnly, CapabilityAccessModes.Execute, out _));
        Assert.False(h.TxReg.TryAuthorize(ownerAPrincipal, invokeOnly, CapabilityAccessModes.Execute, out var error));
        Assert.NotEmpty(error);
        Assert.True(h.TxReg.TryAuthorize(ownerAPrincipal, predOnly, CapabilityAccessModes.Predict, out _));
        Assert.False(h.TxReg.TryAuthorize(ownerAPrincipal, schedOnly, CapabilityAccessModes.Predict, out _));

        // 3. 未初始化句柄与复合、空入口模式均不得直接用于执行。
        Assert.False(h.TxReg.TryAuthorize(ownerAPrincipal, default, CapabilityAccessModes.Execute, out _));
        Assert.False(h.TxReg.TryAuthorize(ownerAPrincipal, execOnly, CapabilityAccessModes.AllCommandModes, out _));
        Assert.False(h.TxReg.TryAuthorize(ownerAPrincipal, execOnly, CapabilityAccessModes.None, out _));

        var root0 = new CommitRoot(h.Scope, new LogicalInstant(100), Revision.Zero, store0, PendingWorkIndex.Empty(h.Scope), 0, 0, null);

        var sBadInvoke = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16);
        sBadInvoke.ExecuteInFrame(h.OwnerA, ctx => Assert.Throws<UnauthorizedAccessException>(() => _ = ctx.Invoke(execOnly, EncodeInt(1))));
        Assert.True(sBadInvoke.IsPoisoned);

        var sBadSched = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16);
        sBadSched.ExecuteInFrame(h.OwnerA, ctx => Assert.Throws<UnauthorizedAccessException>(() => _ = ctx.Schedule(invokeOnly, EncodeInt(1), ctx.Now)));
        Assert.True(sBadSched.IsPoisoned);
    }

    /// <summary>
    /// 验证 <see cref="RejectionPolicy.MustSucceed"/> 与 <see cref="RejectionPolicy.Consumable"/> 结算语义，
    /// 以及投毒故障绝对优先于可消费拒绝的不变量。
    /// </summary>
    [Fact]
    public void RejectionPoliciesAndPoisonPrecedence_ShouldDistinguishFaultVsRejectionSettlement()
    {
        var h = CreateHarness();
        StateHandle stateKey = h.StateReg.Register(h.OwnerA, new SymbolName("val"), EncodeInt(10), IntegerState);
        StateHandle foreignOwnedKey = h.StateReg.Register(h.OwnerB, new SymbolName("other"), EncodeInt(20), IntegerState);

        TransactionHandle dummyFuture = h.TxReg.Register(
            h.OwnerA,
            new NamespaceId("biz"),
            new SymbolName("future"),
            (_, _) => EncodeInt(0),
            TransactionPermissions.Schedulable,
            RequiredInt);

        TransactionHandle bizWork = h.TxReg.Register(
            h.OwnerA,
            new NamespaceId("biz"),
            new SymbolName("attempt"),
            (_, _) => EncodeInt(0),
            TransactionPermissions.All,
            ConsumableInt);

        StateStore store0 = h.StateReg.FreezeAndCreateInitialStore();
        h.TxReg.Freeze();

        WorkId work1 = h.Issuer.AllocateWorkId();
        WorkId siblingWork = h.Issuer.AllocateWorkId();
        PendingWorkIndex pending = PendingWorkIndex.Empty(h.Scope)
            .Add(new PendingWorkEntry(work1, bizWork, EncodeInt(1), new WorkOrderKey(new LogicalInstant(100), 1), new WorkIssuer(WorkIssuerKind.External, default), RejectionPolicy.Consumable, null))
            .Add(new PendingWorkEntry(siblingWork, dummyFuture, EncodeInt(2), new WorkOrderKey(new LogicalInstant(200), 2), new WorkIssuer(WorkIssuerKind.External, default), RejectionPolicy.MustSucceed, null));

        var root0 = new CommitRoot(h.Scope, new LogicalInstant(100), new Revision(5), store0, pending, orderSequence: 2, sameInstantWorkCount: 3, lastCommitRecord: null);

        // 1. MustSucceed 拒绝：即使被外层捕获异常，仍保留 BeforeRoot 与 work1，返回 Faulted。
        var sRequired = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16, currentWorkId: work1);
        sRequired.ExecuteInFrame(h.OwnerA, ctx =>
        {
            ctx.Write(stateKey, EncodeInt(999));
            Assert.Throws<TransactionRejectedException>(() => ctx.Reject("INSUFFICIENT", "required check failed"));
        });
        SessionFinalizeResult reqRes = sRequired.FinalizeRoot(CommitSource.ScheduledWork, work1, bizWork, RejectionPolicy.MustSucceed, true);
        Assert.Equal(TransactionOutcome.Faulted, reqRes.Outcome);
        Assert.Same(root0, reqRes.NewRoot);
        Assert.True(reqRes.NewRoot.PendingWork.TryGet(work1, out _));

        // 2. Consumable 拒绝（无投毒）：即使此前写入过状态、安排过未来工作并 catch 了异常，
        //    仍丢弃全部草稿变更，发布一笔 RejectionSettlement 根：仅移除 work1、保留 siblingWork、Revision + 1、SameInstantWorkCount + 1。
        var sConsumable = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16, currentWorkId: work1);
        sConsumable.ExecuteInFrame(h.OwnerA, ctx =>
        {
            ctx.Write(stateKey, EncodeInt(777));
            _ = ctx.Schedule(dummyFuture, EncodeInt(99), ctx.Now + TimeSpan.FromSeconds(10));
            Assert.Throws<TransactionRejectedException>(() => ctx.Reject("SKIP_OK", "item consumed"));
        });
        SessionFinalizeResult conRes = sConsumable.FinalizeRoot(CommitSource.ScheduledWork, work1, bizWork, RejectionPolicy.Consumable, true);
        Assert.Equal(TransactionOutcome.Rejected, conRes.Outcome);
        Assert.Equal(new Revision(6), conRes.NewRoot.Revision);
        Assert.Equal(4L, conRes.NewRoot.SameInstantWorkCount);
        Assert.Equal(2L, conRes.NewRoot.OrderSequence);
        Assert.Equal(10, conRes.NewRoot.CreateSnapshot().Read(stateKey).AsInt());
        Assert.Equal(1, conRes.NewRoot.PendingWork.Count);
        Assert.False(conRes.NewRoot.PendingWork.TryGet(work1, out _));
        Assert.True(conRes.NewRoot.PendingWork.TryGet(siblingWork, out _));
        Assert.NotNull(conRes.NewRoot.LastCommitRecord);
        Assert.Equal(CommitSource.RejectionSettlement, conRes.NewRoot.LastCommitRecord!.Source);
        Assert.Equal("SKIP_OK", conRes.NewRoot.LastCommitRecord.Rejection!.Code);

        // 3. 投毒覆盖拒绝优先级：即使策略为 Consumable 且调用了 Reject，只要会话同时发生投毒（如越权写），
        //    FinalizeRoot 必须返回 Faulted 并完整保留 BeforeRoot 与 work1（绝不消费该工作项）。
        var sPoisonOverrides = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16, currentWorkId: work1);
        sPoisonOverrides.ExecuteInFrame(h.OwnerA, ctx =>
        {
            Assert.Throws<TransactionRejectedException>(() => ctx.Reject("SKIP_OK", "would consume"));
        });
        // 紧接着同一会话发生协议越权投毒（即便被捕获）。
        sPoisonOverrides.ExecuteInFrame(h.OwnerA, ctx =>
        {
            Assert.Throws<UnauthorizedAccessException>(() => ctx.Write(foreignOwnedKey, EncodeInt(123)));
        });
        SessionFinalizeResult poisonRes = sPoisonOverrides.FinalizeRoot(CommitSource.ScheduledWork, work1, bizWork, RejectionPolicy.Consumable, true);
        Assert.Equal(TransactionOutcome.Faulted, poisonRes.Outcome);
        Assert.Same(root0, poisonRes.NewRoot);
        Assert.True(poisonRes.NewRoot.PendingWork.TryGet(work1, out _));

        // 4. 空拒绝代码必须投毒并抛出 ArgumentException，不得被误作合法业务拒绝。
        var sBadRejectCode = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16, currentWorkId: work1);
        sBadRejectCode.ExecuteInFrame(h.OwnerA, ctx => Assert.Throws<ArgumentException>(() => ctx.Reject("   ", "bad")));
        Assert.True(sBadRejectCode.IsPoisoned);
        Assert.Equal(TransactionOutcome.Faulted, sBadRejectCode.FinalizeRoot(CommitSource.ScheduledWork, work1, bizWork, RejectionPolicy.Consumable, true).Outcome);
    }

    /// <summary>
    /// 验证 <see cref="DispatchExtensions.Schedule"/> 对历史时刻（<c>dueAt &lt; Now</c>）投毒并拒绝，
    /// 同时允许同刻（<c>dueAt == Now</c>）调度。
    /// </summary>
    [Fact]
    public void Schedule_PastDueAt_ShouldPoisonAndThrowWhileSameInstantSucceeds()
    {
        var h = CreateHarness();
        TransactionHandle target = h.TxReg.Register(
            h.OwnerA,
            new NamespaceId("sched"),
            new SymbolName("ping"),
            (_, _) => EncodeInt(0),
            TransactionPermissions.Schedulable,
            RequiredInt);

        StateStore store0 = h.StateReg.FreezeAndCreateInitialStore();
        h.TxReg.Freeze();
        var root0 = new CommitRoot(h.Scope, new LogicalInstant(1_000), Revision.Zero, store0, PendingWorkIndex.Empty(h.Scope), 0, 0, null);

        // 1. dueAt < Now 即使被捕获也必须投毒当前事务。
        var sPast = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16);
        sPast.ExecuteInFrame(h.OwnerA, ctx =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                ctx.Schedule(target, EncodeInt(1), ctx.Now - TimeSpan.FromTicks(1)));
        });
        Assert.True(sPast.IsPoisoned);
        SessionFinalizeResult pastRes = sPast.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, true);
        Assert.Equal(TransactionOutcome.Faulted, pastRes.Outcome);
        Assert.Same(root0, pastRes.NewRoot);

        // 2. dueAt == Now 合法入表。
        var sSameInstant = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16);
        WorkId sameInstantId = default;
        sSameInstant.ExecuteInFrame(h.OwnerA, ctx =>
        {
            sameInstantId = ctx.Schedule(target, EncodeInt(7), ctx.Now);
        });
        SessionFinalizeResult sameRes = sSameInstant.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, true);
        Assert.Equal(TransactionOutcome.Committed, sameRes.Outcome);
        Assert.True(sameRes.NewRoot.PendingWork.TryGet(sameInstantId, out PendingWorkEntry? entry));
        Assert.Equal(root0.Now, entry!.OrderKey.DueAt);
    }
}
