// ============================================================================
// 模块分层：Test - K1 Runtime.Dispatch 单元测试（Avls.Kernel.Tests.Runtime.Dispatch）
// 文件职责：验证 F09 同句柄多实例复用与取消隔离、四类权限标志（ExternalExecutable/
//           InternalInvokable/Schedulable/Predictable）强制校验、Consumable 与 MustSucceed
//           拒绝结算策略、投毒故障覆盖业务拒绝优先级以及 Schedule(dueAt < Now) 投毒防御。
// ============================================================================

using System.Globalization;
using System.Text.Json;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;

namespace Avls.Kernel.Tests.Runtime.Dispatch;

/// <summary>
/// 针对 <see cref="TransactionRegistry"/>、<see cref="TransactionHandle{TArgs, TResult}"/> 与
/// <see cref="DispatchExtensions"/> 的分派、权限及拒绝结算契约测试套件（含 F09）。
/// </summary>
public sealed class DispatchTests
{
    private sealed class WorkSerialIssuer : IWorkSerialIssuer
    {
        private long _serial;

        public WorkSerialIssuer(RuntimeScopeToken scope)
        {
            Scope = scope;
        }

        public RuntimeScopeToken Scope { get; }

        public WorkId AllocateWorkId() => new(Scope, checked(++_serial));
    }

    private sealed class PayloadArg
    {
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
    /// F09：验证同一 <see cref="TransactionHandle{TArgs, TResult}"/> 可携带不同参数反复调度与执行，
    /// 取消其中某个工作实例仅移除该实例，完整保留事务定义、其余兄弟实例及未受影响的签发者/所有者取消权。
    /// </summary>
    [Fact]
    public void F09_SingleHandleMultipleInstances_CancelOnePreservesDefinitionAndSiblings()
    {
        var h = CreateHarness();
        var argCodec = new JsonValueCodec<PayloadArg>();
        StateKey<int> accKey = h.StateReg.Register(h.OwnerA, new SymbolName("acc"), 0, null, false, null);

        TransactionHandle<PayloadArg, int> addHandle = h.TxReg.Register<PayloadArg, int>(
            h.OwnerA,
            new NamespaceId("math"),
            new SymbolName("add_delta"),
            (ctx, arg) =>
            {
                int next = ctx.Read(accKey) + arg.Delta;
                ctx.Write(accKey, next);
                return next;
            },
            TransactionPermissions.All,
            RejectionPolicy.MustSucceed,
            argCodec,
            resultCodec: null);

        var payloadStructuredCodec = new DelegateStructuredCodec<PayloadArg>(
            elem =>
            {
                var p = JsonSerializer.Deserialize<PayloadArg>(elem.GetRawText());
                return p is not null ? (true, p, string.Empty) : (false, new PayloadArg(), "Expected PayloadArg");
            },
            p => StructuredPayload.FromJson(JsonSerializer.Serialize(p)));
        var intStructuredCodec = new DelegateStructuredCodec<int>(
            elem => elem.TryGetInt32(out int v) ? (true, v, string.Empty) : (false, 0, "Expected int"),
            v => StructuredPayload.FromJson(v.ToString(CultureInfo.InvariantCulture)));

        h.TxReg.ExportTransaction(
            addHandle,
            new ExportRegistrationOptions
            {
                PublicName = "math.add_delta",
                Description = "Add delta to accumulator",
                InputSchema = StructuredSchema.Object([], allowAdditionalProperties: true),
                Visibility = ExportVisibility.RuntimeOwners
            },
            payloadStructuredCodec,
            intStructuredCodec);

        TransactionHandle<int, Unit> orchestrator = h.TxReg.Register<int, Unit>(
            h.OwnerB,
            new NamespaceId("orch"),
            new SymbolName("submit_three"),
            (ctx, unused) =>
            {
                var p = new PayloadArg { Delta = 10 };
                _ = ctx.Schedule(addHandle, p, ctx.Now + TimeSpan.FromSeconds(1));
                p.Delta = 20;
                _ = ctx.Schedule(addHandle, p, ctx.Now + TimeSpan.FromSeconds(2));
                p.Delta = 30;
                _ = ctx.Schedule(addHandle, p, ctx.Now + TimeSpan.FromSeconds(3));
                return Unit.Value;
            },
            TransactionPermissions.All,
            RejectionPolicy.MustSucceed,
            null,
            null);

        StateStore store0 = h.StateReg.FreezeAndCreateInitialStore();
        h.TxReg.Freeze();
        var root0 = new CommitRoot(h.Scope, new LogicalInstant(100), Revision.Zero, store0, PendingWorkIndex.Empty(h.Scope), 0, 0, null);

        // 1. 安排 3 个实例（使用同一个 mutable PayloadArg 修改后依次传入，验证参数冻结隔离）。
        var sSchedule = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16);
        sSchedule.ExecuteInFrame(h.OwnerB, ctx => ctx.Invoke(orchestrator, 1));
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
        SessionFinalizeResult cancelRes = sCancel.FinalizeRoot(CommitSource.Cancel, w2, addHandle.Token, RejectionPolicy.MustSucceed, false);
        Assert.Equal(TransactionOutcome.Committed, cancelRes.Outcome);
        Assert.Equal(2, cancelRes.NewRoot.PendingWork.Count);
        Assert.True(cancelRes.NewRoot.PendingWork.TryGet(w1, out PendingWorkEntry? entry1));
        Assert.True(cancelRes.NewRoot.PendingWork.TryGet(w3, out PendingWorkEntry? entry3));

        // 4. 依次执行保留下来的 w1 (+10)、w3 (+30) 与同一句柄第 4 次执行 (+40)，验证总结果 = 80。
        Assert.True(h.TxReg.TryResolve(addHandle.Token, TransactionPermissions.Schedulable, typeof(PayloadArg), typeof(int), out TransactionDefinition? addDef, out _, out _));
        Assert.True(addHandle.IsValid);

        CommitRoot currentRoot = cancelRes.NewRoot;
        foreach (PendingWorkEntry entry in new[] { entry1!, entry3! })
        {
            Assert.True(currentRoot.PendingWork.TryRemove(entry.Id, out _, out PendingWorkIndex afterDeque));
            var execSession = new TransactionSession(currentRoot, currentRoot.Now, h.Issuer, h.TxReg, [], 64, 16, entry.Id, afterDeque);
            addDef!.ExecuteFrozenInSession(execSession, entry.Issuer.Principal, entry.FrozenArgs);
            SessionFinalizeResult execRes = execSession.FinalizeRoot(CommitSource.ScheduledWork, entry.Id, entry.Transaction, entry.RejectionPolicy, true);
            Assert.Equal(TransactionOutcome.Committed, execRes.Outcome);
            currentRoot = execRes.NewRoot;
        }

        // 第 4 次直接复用同一句柄执行 (+40)。
        var ownerAPrincipal = CallerPrincipal.FromOwner(h.OwnerA);
        Assert.True(h.TxReg.TryValidateAndFreezeArgsForCaller(ownerAPrincipal, addHandle, new PayloadArg { Delta = 40 }, CapabilityAccessModes.Execute, out _, out object? frozen4, out _, out _, out _, out _));
        var s4 = new TransactionSession(currentRoot, currentRoot.Now, h.Issuer, h.TxReg, [], 64, 16);
        object? res4 = addDef!.ExecuteFrozenInSession(s4, ownerAPrincipal, frozen4);
        SessionFinalizeResult final4 = s4.FinalizeRoot(CommitSource.Execute, null, addHandle.Token, RejectionPolicy.MustSucceed, true);
        Assert.Equal(TransactionOutcome.Committed, final4.Outcome);
        Assert.Equal(80, res4);
        Assert.Equal(80, final4.NewRoot.CreateSnapshot().Read(accKey));
    }

    /// <summary>
    /// 验证四类入口权限标志、注册防重、冻结后拒绝注册及非法句柄/类型不匹配校验。
    /// </summary>
    [Fact]
    public void DispatchPermissionsAndRegistryGuards_ShouldEnforceExactPermissionsAndSignatures()
    {
        var h = CreateHarness();
        NamespaceId ns = new("perm");

        TransactionHandle<int, int> execOnly = h.TxReg.Register<int, int>(h.OwnerA, ns, new SymbolName("exec_only"), (_, x) => x, TransactionPermissions.ExternalExecutable, RejectionPolicy.MustSucceed, null, null);
        TransactionHandle<int, int> invokeOnly = h.TxReg.Register<int, int>(h.OwnerA, ns, new SymbolName("invoke_only"), (_, x) => x, TransactionPermissions.InternalInvokable, RejectionPolicy.MustSucceed, null, null);
        TransactionHandle<int, int> schedOnly = h.TxReg.Register<int, int>(h.OwnerA, ns, new SymbolName("sched_only"), (_, x) => x, TransactionPermissions.Schedulable, RejectionPolicy.MustSucceed, null, null);
        TransactionHandle<int, int> predOnly = h.TxReg.Register<int, int>(h.OwnerA, ns, new SymbolName("pred_only"), (_, x) => x, TransactionPermissions.Predictable, RejectionPolicy.MustSucceed, null, null);

        // 1. 重复 (Owner, Namespace, Name) 注册抛 InvalidOperationException；装配期不安全类型抛 InvalidOperationException。
        Assert.Throws<InvalidOperationException>(() =>
            h.TxReg.Register<int, int>(h.OwnerA, ns, new SymbolName("exec_only"), (_, x) => x, TransactionPermissions.All, RejectionPolicy.MustSucceed, null, null));
        Assert.Throws<InvalidOperationException>(() =>
            h.TxReg.Register<PayloadArg, int>(h.OwnerA, ns, new SymbolName("unsafe_arg"), (_, _) => 0, TransactionPermissions.All, RejectionPolicy.MustSucceed, null, null));
        Assert.Throws<InvalidOperationException>(() =>
            h.TxReg.Register<int, PayloadArg>(h.OwnerA, ns, new SymbolName("unsafe_ret"), (_, _) => new PayloadArg(), TransactionPermissions.All, RejectionPolicy.MustSucceed, null, null));

        StateStore store0 = h.StateReg.FreezeAndCreateInitialStore();
        h.TxReg.Freeze();

        Assert.Throws<InvalidOperationException>(() =>
            h.TxReg.Register<int, int>(h.OwnerA, ns, new SymbolName("late"), (_, x) => x, TransactionPermissions.All, RejectionPolicy.MustSucceed, null, null));

        // 2. 校验 ExternalExecutable 与 Predictable。
        var ownerAPrincipal = CallerPrincipal.FromOwner(h.OwnerA);
        Assert.True(h.TxReg.TryValidateAndFreezeArgsForCaller(ownerAPrincipal, execOnly, 1, CapabilityAccessModes.Execute, out _, out _, out _, out _, out _, out _));
        Assert.False(h.TxReg.TryValidateAndFreezeArgsForCaller(ownerAPrincipal, invokeOnly, 1, CapabilityAccessModes.Execute, out _, out _, out _, out _, out _, out bool isPermErr));
        Assert.True(isPermErr);

        Assert.True(h.TxReg.TryValidateAndFreezePredictionArgsForOwner(h.OwnerA, predOnly.Token, 1, typeof(int), out _, out _, out _, out _));
        Assert.False(h.TxReg.TryValidateAndFreezePredictionArgsForOwner(h.OwnerA, schedOnly.Token, 1, typeof(int), out _, out _, out _, out _));

        // 3. 校验未初始化句柄与类型不匹配。
        Assert.False(h.TxReg.TryValidateAndFreezeArgsForCaller(ownerAPrincipal, default(TransactionHandle<int, int>), 1, CapabilityAccessModes.Execute, out _, out _, out _, out _, out _, out _));
        Assert.False(h.TxReg.TryResolve(execOnly.Token, TransactionPermissions.ExternalExecutable, typeof(string), typeof(int), out _, out _, out _));
        Assert.False(h.TxReg.TryResolve(execOnly.Token, TransactionPermissions.ExternalExecutable, typeof(int), typeof(string), out _, out _, out _));

        // 4. 在事务内部检验 Invoke 缺乏 InternalInvokable 与 Schedule 缺乏 Schedulable 均投毒并抛 UnauthorizedAccessException。
        var root0 = new CommitRoot(h.Scope, new LogicalInstant(100), Revision.Zero, store0, PendingWorkIndex.Empty(h.Scope), 0, 0, null);

        var sBadInvoke = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16);
        sBadInvoke.ExecuteInFrame(h.OwnerA, ctx => Assert.Throws<UnauthorizedAccessException>(() => _ = ctx.Invoke(execOnly, 1)));
        Assert.True(sBadInvoke.IsPoisoned);

        var sBadSched = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16);
        sBadSched.ExecuteInFrame(h.OwnerA, ctx => Assert.Throws<UnauthorizedAccessException>(() => _ = ctx.Schedule(invokeOnly, 1, ctx.Now)));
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
        StateKey<int> stateKey = h.StateReg.Register(h.OwnerA, new SymbolName("val"), 10, null, false, null);
        StateKey<int> foreignOwnedKey = h.StateReg.Register(h.OwnerB, new SymbolName("other"), 20, null, false, null);

        TransactionHandle<int, Unit> dummyFuture = h.TxReg.Register<int, Unit>(
            h.OwnerA,
            new NamespaceId("biz"),
            new SymbolName("future"),
            (_, _) => Unit.Value,
            TransactionPermissions.Schedulable,
            RejectionPolicy.MustSucceed,
            null,
            null);

        TransactionHandle<int, Unit> bizWork = h.TxReg.Register<int, Unit>(
            h.OwnerA,
            new NamespaceId("biz"),
            new SymbolName("attempt"),
            (_, _) => Unit.Value,
            TransactionPermissions.All,
            RejectionPolicy.Consumable,
            null,
            null);

        StateStore store0 = h.StateReg.FreezeAndCreateInitialStore();
        h.TxReg.Freeze();

        WorkId work1 = h.Issuer.AllocateWorkId();
        WorkId siblingWork = h.Issuer.AllocateWorkId();
        PendingWorkIndex pending = PendingWorkIndex.Empty(h.Scope)
            .Add(new PendingWorkEntry(work1, bizWork.Token, 1, new WorkOrderKey(new LogicalInstant(100), 1), new WorkIssuer(WorkIssuerKind.External, default), RejectionPolicy.Consumable, null))
            .Add(new PendingWorkEntry(siblingWork, dummyFuture.Token, 2, new WorkOrderKey(new LogicalInstant(200), 2), new WorkIssuer(WorkIssuerKind.External, default), RejectionPolicy.MustSucceed, null));

        var root0 = new CommitRoot(h.Scope, new LogicalInstant(100), new Revision(5), store0, pending, orderSequence: 2, sameInstantWorkCount: 3, lastCommitRecord: null);

        // 1. MustSucceed 拒绝：即使被外层捕获异常，仍保留 BeforeRoot 与 work1，返回 Faulted。
        var sRequired = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16, currentWorkId: work1);
        sRequired.ExecuteInFrame(h.OwnerA, ctx =>
        {
            ctx.Write(stateKey, 999);
            Assert.Throws<TransactionRejectedException>(() => ctx.Reject("INSUFFICIENT", "required check failed"));
        });
        SessionFinalizeResult reqRes = sRequired.FinalizeRoot(CommitSource.ScheduledWork, work1, bizWork.Token, RejectionPolicy.MustSucceed, true);
        Assert.Equal(TransactionOutcome.Faulted, reqRes.Outcome);
        Assert.Same(root0, reqRes.NewRoot);
        Assert.True(reqRes.NewRoot.PendingWork.TryGet(work1, out _));

        // 2. Consumable 拒绝（无投毒）：即使此前写入过状态、安排过未来工作并 catch 了异常，
        //    仍丢弃全部草稿变更，发布一笔 RejectionSettlement 根：仅移除 work1、保留 siblingWork、Revision + 1、SameInstantWorkCount + 1。
        var sConsumable = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16, currentWorkId: work1);
        sConsumable.ExecuteInFrame(h.OwnerA, ctx =>
        {
            ctx.Write(stateKey, 777);
            _ = ctx.Schedule(dummyFuture, 99, ctx.Now + TimeSpan.FromSeconds(10));
            Assert.Throws<TransactionRejectedException>(() => ctx.Reject("SKIP_OK", "item consumed"));
        });
        SessionFinalizeResult conRes = sConsumable.FinalizeRoot(CommitSource.ScheduledWork, work1, bizWork.Token, RejectionPolicy.Consumable, true);
        Assert.Equal(TransactionOutcome.Rejected, conRes.Outcome);
        Assert.Equal(new Revision(6), conRes.NewRoot.Revision);
        Assert.Equal(4L, conRes.NewRoot.SameInstantWorkCount);
        Assert.Equal(2L, conRes.NewRoot.OrderSequence);
        Assert.Equal(10, conRes.NewRoot.CreateSnapshot().Read(stateKey));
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
            Assert.Throws<UnauthorizedAccessException>(() => ctx.Write(foreignOwnedKey, 123));
        });
        SessionFinalizeResult poisonRes = sPoisonOverrides.FinalizeRoot(CommitSource.ScheduledWork, work1, bizWork.Token, RejectionPolicy.Consumable, true);
        Assert.Equal(TransactionOutcome.Faulted, poisonRes.Outcome);
        Assert.Same(root0, poisonRes.NewRoot);
        Assert.True(poisonRes.NewRoot.PendingWork.TryGet(work1, out _));

        // 4. 空拒绝代码必须投毒并抛出 ArgumentException，不得被误作合法业务拒绝。
        var sBadRejectCode = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16, currentWorkId: work1);
        sBadRejectCode.ExecuteInFrame(h.OwnerA, ctx => Assert.Throws<ArgumentException>(() => ctx.Reject("   ", "bad")));
        Assert.True(sBadRejectCode.IsPoisoned);
        Assert.Equal(TransactionOutcome.Faulted, sBadRejectCode.FinalizeRoot(CommitSource.ScheduledWork, work1, bizWork.Token, RejectionPolicy.Consumable, true).Outcome);
    }

    /// <summary>
    /// 验证 <see cref="DispatchExtensions.Schedule{TArgs, TResult}"/> 对历史时刻（<c>dueAt &lt; Now</c>）投毒并拒绝，
    /// 同时允许同刻（<c>dueAt == Now</c>）调度。
    /// </summary>
    [Fact]
    public void Schedule_PastDueAt_ShouldPoisonAndThrowWhileSameInstantSucceeds()
    {
        var h = CreateHarness();
        TransactionHandle<int, Unit> target = h.TxReg.Register<int, Unit>(
            h.OwnerA,
            new NamespaceId("sched"),
            new SymbolName("ping"),
            (_, _) => Unit.Value,
            TransactionPermissions.Schedulable,
            RejectionPolicy.MustSucceed,
            null,
            null);

        StateStore store0 = h.StateReg.FreezeAndCreateInitialStore();
        h.TxReg.Freeze();
        var root0 = new CommitRoot(h.Scope, new LogicalInstant(1_000), Revision.Zero, store0, PendingWorkIndex.Empty(h.Scope), 0, 0, null);

        // 1. dueAt < Now 即使被捕获也必须投毒当前事务。
        var sPast = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16);
        sPast.ExecuteInFrame(h.OwnerA, ctx =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                ctx.Schedule(target, 1, ctx.Now - TimeSpan.FromTicks(1)));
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
            sameInstantId = ctx.Schedule(target, 7, ctx.Now);
        });
        SessionFinalizeResult sameRes = sSameInstant.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, true);
        Assert.Equal(TransactionOutcome.Committed, sameRes.Outcome);
        Assert.True(sameRes.NewRoot.PendingWork.TryGet(sameInstantId, out PendingWorkEntry? entry));
        Assert.Equal(root0.Now, entry!.OrderKey.DueAt);
    }
}
