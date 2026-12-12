// ============================================================================
// 模块分层：Test - Avls.Kernel.Tests.Runtime.Dispatch
// 文件职责：验证跨入口字节隔离、验证器保护、输出失败与原子回滚、预测后门控及暂定回执。
// ============================================================================

using Avls.Hosting;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;
using Avls.Kernel.Runtime.Scheduling;
using static Avls.Kernel.Tests.Foundation.Primitives.BinaryFixture;

namespace Avls.Kernel.Tests.Runtime.Dispatch;

/// <summary>使用最小原始协议，独立验证内核强制执行的身份、单值、作用域和结算约束。</summary>
public sealed class EncodedContractTests
{
    private static readonly NamespaceId Ns = new("contract");

    /// <summary>同一缓冲区反复改写，执行、延迟任务、预测均只使用自身接纳时的字节，宿主排队期间不运行验证器。</summary>
    [Fact]
    public async Task V04_ExecuteSchedulePrediction_KeepIndependentBytes()
    {
        var b = new KernelRuntimeBuilder();
        var owner = b.RegisterOwner(Ns, new("owner"));
        var observed = new List<byte>();
        int validations = 0;
        var command = b.RegisterTransaction(owner, Ns, new("take"), (_, arg) =>
        {
            observed.Add(arg.ToArray()[0]);
            return arg;
        }, TransactionPermissions.All, new(RejectionPolicy.MustSucceed,
            arg => { validations++; return arg.Length == 1; }, arg => arg.Length == 1));
        byte[] buffer = [1];
        b.RegisterPrediction(owner, (_, now, horizon) =>
        {
            var due = new LogicalInstant(2);
            if (now >= due || horizon < due) return [];
            buffer[0] = 3;
            var action = PredictionCandidate.Create(due, command, EncodedValue.CopyFrom(buffer));
            buffer[0] = 99;
            return [action];
        });
        using var rt = b.Build();
        var client = rt.CreateClient(owner);
        using var host = new BoundedKernelHost(rt, autoDrive: false);
        var immediate = host.SubmitExecuteAsync(client, command, EncodedValue.CopyFrom(buffer));
        buffer[0] = 2;
        var scheduled = host.SubmitScheduleAsync(client, command, EncodedValue.CopyFrom(buffer), new(1));
        buffer[0] = 98;
        Assert.Equal(0, validations);
        var advance = host.AdvanceToAsync(new(4));
        var all = Task.WhenAll(immediate, scheduled, advance);
        for (int i = 0; i < 32 && !all.IsCompleted; i++) host.PumpOnce();
        await all.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ExecuteStatus.Committed, (await immediate).Status);
        Assert.Equal(AdmissionStatus.Accepted, (await scheduled).Status);
        Assert.Equal(ExecutionStopReason.Completed, (await advance).StopReason);
        Assert.Equal(new byte[] { 1, 2, 3 }, observed);
        Assert.Equal(99, buffer[0]);
    }

    /// <summary>初值验证器尝试重入注册表、接纳验证器尝试重入驱动或抛错，均不留下半个注册或工作。</summary>
    [Fact]
    public void C04_ValidatorFailureOrCaughtReentry_FailsClosedBeforeAdmission()
    {
        var b = new KernelRuntimeBuilder();
        var owner = b.RegisterOwner(Ns, new("owner"));
        Assert.Throws<InvalidOperationException>(() => b.RegisterState(owner, new("state"), EncodeInt(0), new(_ =>
        {
            Assert.Throws<InvalidOperationException>(() => b.RegisterOwner(Ns, new("other")));
            return true;
        })));
        var key = b.RegisterState(owner, new("state"), EncodeInt(0), IntegerState);
        Assert.Equal(0, key.SlotIndex);
        KernelRuntime? runtime = null;
        int calls = 0;
        var command = b.RegisterTransaction(owner, Ns, new("entry"), (_, x) =>
        {
            calls++;
            return x;
        }, TransactionPermissions.All, new(RejectionPolicy.Consumable, x =>
        {
            if (x.AsInt() == 1) throw new InvalidOperationException("sensitive error");
            Assert.NotNull(runtime);
            Assert.Throws<InvalidOperationException>(() => runtime.Step(new(1)));
            Assert.Throws<InvalidOperationException>(() => runtime.GetSnapshot());
            return true;
        }, FourBytes));
        using var rt = b.Build();
        runtime = rt;
        foreach (var input in new[] { 0, 1 })
        {
            var result = rt.Execute(rt.CreateClient(owner), command, EncodeInt(input));
            Assert.Equal(ExecuteStatus.Faulted, result.Status);
            Assert.Equal(RuntimeStatus.Faulted, rt.Status);
            Assert.False(result.HasResult);
            Assert.Null(result.WorkId);
            Assert.Equal(Revision.Zero, rt.Revision);
            Assert.Equal(LogicalInstant.Zero, rt.Now);
            Assert.Empty(rt.GetPendingWorkSnapshot());
            Assert.DoesNotContain("sensitive", result.Diagnostic);
            Assert.Equal(0, calls);
            Assert.True(rt.TryClearFault(out _));
        }
    }

    /// <summary>状态验证不能通过闭包读写执行帧。非法写、非法输出及验证异常即使被捕获也必须回滚整根。</summary>
    /// <param name="failure">依次模拟状态越界、超长、空引用、回调越权、非法输出、空输出、超长输出和输出验证器异常。</param>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void C05_C06_InvalidStateOrNestedResult_CannotCommit(int failure)
    {
        var b = new KernelRuntimeBuilder(new() { MaxEncodedValueBytes = 4 });
        var a = b.RegisterOwner(Ns, new("a"));
        var other = b.RegisterOwner(Ns, new("b"));
        TransactionContext? captured = null;
        bool ValidateState(EncodedValue value)
        {
            if (failure == 3 && captured is not null)
            {
                Assert.Throws<InvalidOperationException>(() => captured.Now);
            }

            return FourBytes(value) && value.AsInt() >= 0;
        }

        var parent = b.RegisterState(a, new("one"), EncodeInt(1), IntegerState);
        var child = b.RegisterState(other, new("two"), EncodeInt(2), new(ValidateState));
        var later = b.RegisterTransaction(other, Ns, new("later"), (_, x) => x,
            TransactionPermissions.Schedulable, RequiredInt);
        var oversized = EncodedValue.CopyFrom(new byte[5]);
        var invoke = b.RegisterTransaction(other, Ns, new("invoke"), (ctx, x) =>
        {
            ctx.Schedule(later, x, new(1));
            captured = ctx;
            ctx.Write(child, failure switch { 0 => EncodeInt(-1), 1 => oversized, 2 => default!, _ => x });
            return failure switch { 4 => EncodedValue.CopyFrom([]), 5 => default!, 6 => oversized, _ => x };
        }, TransactionPermissions.InternalInvokable, new(RejectionPolicy.MustSucceed,
            FourBytes, value => failure == 7 ? throw new InvalidOperationException("invalid") : FourBytes(value)));
        b.Export(invoke, new());
        b.GrantAccess(invoke, CallerPrincipal.FromOwner(a), CapabilityAccessModes.Invoke);
        bool caught = false;
        var root = b.RegisterTransaction(a, Ns, new("root"), (ctx, x) =>
        {
            ctx.Write(parent, x);
            try { ctx.Invoke(invoke, x); }
            catch (InvalidOperationException) { caught = true; }
            return x;
        }, TransactionPermissions.ExternalExecutable, ConsumableInt);
        using var rt = b.Build();
        var result = rt.Execute(rt.CreateClient(a), root, EncodeInt(99));
        Assert.True(caught);
        Assert.Equal(ExecuteStatus.Faulted, result.Status);
        Assert.False(result.HasResult);
        Assert.Null(result.Result);
        Assert.Equal(1, rt.Revision.Value);
        Assert.Equal(1, rt.GetSnapshot().Read(parent).AsInt());
        Assert.Equal(2, rt.GetSnapshot().Read(child).AsInt());
        Assert.Equal(result.WorkId, Assert.Single(rt.GetPendingWorkSnapshot()).Id);
    }

    /// <summary>查询未解码的输入、未通过输出验证的结果和无限递归都不能产生提交或可见结果。</summary>
    [Fact]
    public void C07_QueryOutputFailureAndDepthLimit_DoNotWrite()
    {
        var b = new KernelRuntimeBuilder(new() { MaxInvokeDepth = 3 });
        var owner = b.RegisterOwner(Ns, new("owner"));
        var key = b.RegisterState(owner, new("state"), EncodeInt(0), IntegerState);
        int calls = 0;
        var broken = b.RegisterQuery(owner, Ns, new("bad"), (ctx, x) =>
        {
            calls++;
            return EncodedValue.CopyFrom([]);
        }, new(FourBytes, FourBytes));
        QueryHandle loop = default;
        int depth = 0;
        loop = b.RegisterQuery(owner, Ns, new("loop"), (ctx, x) =>
        {
            depth++;
            _ = ctx.Query(loop, x);
            return x;
        }, new(FourBytes, FourBytes));
        var root = b.RegisterTransaction(owner, Ns, new("entry"), (ctx, x) =>
        {
            ctx.Write(key, x);
            try { ctx.Query(broken, x); }
            catch (InvalidOperationException) { }
            return x;
        }, TransactionPermissions.ExternalExecutable, RequiredInt);
        using var rt = b.Build();
        var client = rt.CreateClient(owner);
        Assert.Equal(QueryStatus.InvalidInput, client.Query(broken, EncodedValue.CopyFrom([])).Status);
        Assert.Equal(0, calls);
        var query = client.Query(broken, EncodeInt(7));
        Assert.Equal(QueryStatus.Faulted, query.Status);
        Assert.False(query.HasResult);
        Assert.Null(query.Result);
        Assert.Equal(1, calls);
        Assert.Equal(QueryStatus.Faulted, client.Query(loop, EncodeInt(1)).Status);
        Assert.Equal(3, depth);
        Assert.Equal(Revision.Zero, rt.Revision);
        Assert.Equal(ExecuteStatus.Faulted, rt.Execute(client, root, EncodeInt(5)).Status);
        Assert.Equal(0, rt.GetSnapshot().Read(key).AsInt());
    }

    /// <summary>只读适配器捕获解码失败后即使返回合法字节，外部查询仍失败，事务内查询仍回滚。</summary>
    [Fact]
    public void C07_CaughtReadOnlyProtocolFailure_PreventsQueryAndRootSuccess()
    {
        var b = new KernelRuntimeBuilder();
        var owner = b.RegisterOwner(Ns, new("owner"));
        var key = b.RegisterState(owner, new("state"), EncodeInt(0), IntegerState);
        int caught = 0;
        var query = b.RegisterQuery(owner, Ns, new("query"), (ctx, x) =>
        {
            try { ctx.FailProtocol("decoder failed"); }
            catch (InvalidOperationException) { caught++; }
            return x;
        }, new(FourBytes, FourBytes));
        var command = b.RegisterTransaction(owner, Ns, new("write"), (ctx, x) =>
        {
            ctx.Write(key, x);
            try { ctx.Query(query, x); }
            catch (InvalidOperationException) { }
            return x;
        }, TransactionPermissions.ExternalExecutable, RequiredInt);
        using var rt = b.Build();
        var client = rt.CreateClient(owner);
        IReadOnlyStateView snapshot = rt.GetSnapshot();
        Assert.Throws<InvalidOperationException>(() => snapshot.FailProtocol("snapshot"));
        Assert.Equal(QueryStatus.Faulted, client.Query(query, EncodeInt(5)).Status);
        Assert.Equal(ExecuteStatus.Faulted, rt.Execute(client, command, EncodeInt(5)).Status);
        Assert.Equal(2, caught);
        Assert.Equal(0, rt.GetSnapshot().Read(key).AsInt());
    }

    /// <summary>查询帧已退出时，不能只在已结束的回调中记录违规，否则外层事务吞异常后仍可提交。</summary>
    [Fact]
    public void T02_CapturedQueryAfterReturn_PoisonsActiveCaller()
    {
        var b = new KernelRuntimeBuilder();
        var owner = b.RegisterOwner(Ns, new("owner"));
        var key = b.RegisterState(owner, new("state"), EncodeInt(0), IntegerState);
        QueryContext? expired = null;
        var query = b.RegisterQuery(owner, Ns, new("read"), (ctx, x) =>
        {
            expired = ctx;
            return x;
        }, new(FourBytes, FourBytes));
        bool caught = false;
        var command = b.RegisterTransaction(owner, Ns, new("write"), (ctx, x) =>
        {
            ctx.Write(key, x);
            ctx.Query(query, x);
            try { _ = expired?.Read(key); }
            catch (InvalidOperationException) { caught = true; }
            return x;
        }, TransactionPermissions.ExternalExecutable, RequiredInt);
        using var rt = b.Build();
        var receipt = rt.Execute(rt.CreateClient(owner), command, EncodeInt(5));
        Assert.True(caught);
        Assert.Equal(ExecuteStatus.Faulted, receipt.Status);
        Assert.Equal(0, rt.GetSnapshot().Read(key).AsInt());
        Assert.Throws<InvalidOperationException>(() => expired?.Read(key));
    }

    /// <summary>最终约束不能吞掉只读协议失败，也不能通过捕获的已失效事务帧干预正在结算的根。</summary>
    /// <param name="expired">为真时访问失效帧，否则经只读视图主动报告协议失败。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void C07_CaughtFinalConstraintViolation_RollsBackDraft(bool expired)
    {
        var b = new KernelRuntimeBuilder();
        var owner = b.RegisterOwner(Ns, new("owner"));
        var key = b.RegisterState(owner, new("state"), EncodeInt(0), IntegerState);
        TransactionContext? captured = null;
        bool caught = false;
        b.RegisterConstraint("final", view =>
        {
            if (captured is null) return;
            try
            {
                if (expired) _ = captured.Now;
                else view.Current.FailProtocol("decoder failed");
            }
            catch (InvalidOperationException) { caught = true; }
        }, owner);
        var command = b.RegisterTransaction(owner, Ns, new("write"), (ctx, x) =>
        {
            captured = ctx;
            ctx.Write(key, x);
            return x;
        }, TransactionPermissions.ExternalExecutable, RequiredInt);
        using var rt = b.Build();
        var receipt = rt.Execute(rt.CreateClient(owner), command, EncodeInt(5));
        Assert.True(caught);
        Assert.Equal(ExecuteStatus.Faulted, receipt.Status);
        Assert.Equal(0, rt.GetSnapshot().Read(key).AsInt());
    }

    /// <summary>父层拒绝或吞掉嵌套拒绝都不得提交任何业务变更，暂定结果不能被当成已结算结果。</summary>
    /// <param name="childRejects">为真时子帧拒绝，否则在子帧正常返回后由父帧拒绝。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void T01_T03_OnlyConsumableSettlementSurvives(bool childRejects)
    {
        var b = new KernelRuntimeBuilder();
        var owner = b.RegisterOwner(Ns, new("owner"));
        var key = b.RegisterState(owner, new("value"), EncodeInt(0), IntegerState);
        var command = b.RegisterTransaction(owner, Ns, new("inner"), (ctx, arg) =>
        {
            ctx.Write(key, arg);
            if (childRejects) ctx.Reject("child", "declined");
            return arg;
        }, TransactionPermissions.InternalInvokable, RequiredInt);
        InvokeReceipt? provisional = null;
        var root = b.RegisterTransaction(owner, Ns, new("root"), (ctx, x) =>
        {
            try
            {
                provisional = ctx.Invoke(command, x);
                ctx.Reject("parent", "declined");
            }
            catch (TransactionRejectedException) { }
            return x;
        }, TransactionPermissions.ExternalExecutable, ConsumableInt);
        using var rt = b.Build();
        var receipt = rt.Execute(rt.CreateClient(owner), root, EncodeInt(42));
        Assert.Equal(ExecuteStatus.Rejected, receipt.Status);
        Assert.False(receipt.HasResult);
        Assert.Null(receipt.Result);
        Assert.Equal(childRejects ? "child" : "parent", receipt.Rejection!.Code);
        if (childRejects) Assert.Null(provisional);
        else Assert.Equal(42, provisional!.RequiredResult().AsInt());
        Assert.Equal(1, receipt.AdmissionRevision.Value);
        Assert.Equal(2, receipt.SettlementRevision.Value);
        Assert.Equal(0, rt.GetSnapshot().Read(key).AsInt());
        Assert.Empty(rt.GetPendingWorkSnapshot());
    }

    /// <summary>已导出的同所有者预测同样复核演化后的动态门控，失败策略决定跳过还是完整回滚边界。</summary>
    /// <param name="policy">不可用动作的消费或必要工作语义。</param>
    [Theory]
    [InlineData(RejectionPolicy.Consumable)]
    [InlineData(RejectionPolicy.MustSucceed)]
    public void P03_OwnerPredictionRechecksAvailabilityAfterEvolution(RejectionPolicy policy)
    {
        var b = new KernelRuntimeBuilder();
        var owner = b.RegisterOwner(Ns, new("owner"));
        var open = b.RegisterState(owner, new("open"), EncodeInt(1), IntegerState);
        int calls = 0;
        var tx = b.RegisterTransaction(owner, Ns, new("cross"), (_, x) =>
        {
            calls++;
            return x;
        }, TransactionPermissions.Predictable, new(policy, FourBytes, FourBytes));
        b.Export(tx, new(Availability: (state, _) => state.Read(open).AsInt() == 1));
        b.RegisterEvolution(owner, (ctx, _) => ctx.Write(open, EncodeInt(0)));
        b.RegisterPrediction(owner, (_, _, horizon) => [PredictionCandidate.Create(horizon, tx, EncodeInt(0))]);
        using var rt = b.Build();
        Assert.Single(rt.CreateClient(owner).Discover(CapabilityAccessModes.Predict).Exports);
        var result = rt.AdvanceTo(new LogicalInstant(5));
        Assert.Equal(0, calls);
        bool required = policy == RejectionPolicy.MustSucceed;
        Assert.Equal(required ? ExecutionStopReason.Faulted : ExecutionStopReason.Completed, result.StopReason);
        Assert.Equal(required ? 0 : 5, rt.Now.Ticks);
        Assert.Equal(required ? 0 : 1, rt.Revision.Value);
        Assert.Equal(required ? 1 : 0, rt.GetSnapshot().Read(open).AsInt());
    }
}
