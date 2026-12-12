// ============================================================================
// 模块分层：Test - Avls.Kernel.Tests.Runtime.Dispatch
// 文件职责：迁移能力鉴权、查询、预测与回滚反例，确保所有入口共享同一注册身份。
// ============================================================================

using System.Reflection;
using System.Text;
using Avls.Hosting;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;
using Avls.Kernel.Runtime.Scheduling;
using static Avls.Kernel.Tests.Foundation.Primitives.BinaryFixture;

namespace Avls.Kernel.Tests.Runtime.Dispatch;

/// <summary>沿用 R31-T01–T07、A01–A08、E01–E02 的输入、授权、回滚与并发反例，覆盖 R4 的统一句柄语义。</summary>
public sealed class CapabilityExportAuthQueryR31Tests
{
    private static readonly NamespaceId Ns = new("dom");
    private static readonly QueryRegistrationOptions ReadInt = new(FourBytes, FourBytes);

    private static LogicalInstant Minutes(int value) => new(TimeSpan.FromMinutes(value).Ticks);

    /// <summary>验证注册失败不占槽、默认私有、仅有一个执行身份，构建后所有装配入口均冻结。</summary>
    [Fact]
    public void R31_T01_T02_SingleDefinitionDefaultPrivateAndFreezeGuards_ShouldHold()
    {
        var method = Assert.Single(typeof(KernelRuntimeBuilder).GetMethods(), m => m.Name == "RegisterTransaction");
        Assert.False(method.IsGenericMethod);
        Assert.False(method.GetParameters().Single(p => p.ParameterType == typeof(TransactionPermissions)).HasDefaultValue);
        Assert.False(method.GetParameters().Single(p => p.ParameterType == typeof(TransactionRegistrationOptions)).HasDefaultValue);
        var b = new KernelRuntimeBuilder();
        var a = b.RegisterOwner(Ns, new("a"));
        var other = b.RegisterOwner(Ns, new("b"));
        var ext = b.RegisterExternalPrincipal(Ns, new("ext"));
        var grantee = CallerPrincipal.FromOwner(other);
        var sum = b.RegisterState(a, new("sum"), EncodeInt(0), IntegerState);
        var hidden = b.RegisterTransaction(a, Ns, new("private_op"), (_, x) => x, TransactionPermissions.All, RequiredInt);
        var query = b.RegisterQuery(a, Ns, new("read"), (_, x) => x, ReadInt);
        Assert.Throws<InvalidOperationException>(() => b.GrantAccess(hidden, grantee, CapabilityAccessModes.Invoke));
        Assert.Throws<InvalidOperationException>(() => b.GrantAccess(query, grantee, CapabilityAccessModes.Query));
        var add = b.RegisterTransaction(a, Ns, new("add"), (ctx, arg) =>
        {
            var next = EncodeInt(ctx.Read(sum).AsInt() + arg.AsInt());
            ctx.Write(sum, next);
            return next;
        }, TransactionPermissions.All, RequiredInt);
        b.Export(add, new());
        b.GrantAccess(add, CallerPrincipal.FromExternal(ext), CapabilityAccessModes.Execute);
        Assert.Throws<InvalidOperationException>(() => b.Export(add, new()));
        Assert.Throws<InvalidOperationException>(() => b.RegisterTransaction(a, Ns, new("add"), (_, x) => x,
            TransactionPermissions.All, RequiredInt));
        Assert.Throws<ArgumentException>(() => b.RegisterTransaction(a, Ns, new("bad"), (_, x) => x,
            (TransactionPermissions)256, RequiredInt));
        Assert.Throws<InvalidOperationException>(() => b.RegisterQuery(a, Ns, new("read"), (_, x) => x, ReadInt));
        Assert.Throws<ArgumentException>(() => b.GrantAccess(add, grantee, CapabilityAccessModes.Query));
        Assert.Throws<ArgumentException>(() => b.GrantAccess(add, default, CapabilityAccessModes.Invoke));
        Assert.Equal(2, b.TransactionDefinitionCount);
        Assert.Equal(1, b.ExportCount);
        Assert.Equal(1, b.QueryDefinitionCount);

        using var rt = b.Build();
        Assert.Throws<InvalidOperationException>(() => b.RegisterOwner(Ns, new("late")));
        Assert.Throws<InvalidOperationException>(() => b.RegisterExternalPrincipal(Ns, new("late")));
        Assert.Throws<InvalidOperationException>(() => b.RegisterState(a, new("late"), EncodeInt(0), IntegerState));
        Assert.Throws<InvalidOperationException>(() => b.RegisterTransaction(a, Ns, new("late"), (_, x) => x,
            TransactionPermissions.All, RequiredInt));
        Assert.Throws<InvalidOperationException>(() => b.RegisterQuery(a, Ns, new("late"), (_, x) => x, ReadInt));
        Assert.Throws<InvalidOperationException>(() => b.Export(hidden, new()));
        Assert.Throws<InvalidOperationException>(() => b.GrantAccess(add, grantee, CapabilityAccessModes.Execute));
        Assert.Throws<InvalidOperationException>(() => b.GrantRead(sum, other));
        var local = rt.CreateClient(a);
        Assert.Empty(rt.CreateClient(other).Discover().Exports);
        Assert.Equal(add, Assert.Single(local.Discover().Exports).Transaction);
        Assert.Equal(10, rt.Execute(local, add, EncodeInt(10)).Result!.AsInt());
        var result = rt.Execute(rt.CreateClient(ext), add, EncodeInt(15));
        Assert.Equal(ExecuteStatus.Committed, result.Status);
        Assert.Equal(25, result.Result!.AsInt());
        Assert.Equal(25, rt.GetSnapshot().Read(sum).AsInt());
    }

    /// <summary>发现快照只保留授权后的句柄和模式，谓词按调用主体逐位评估，不会修改已注册定义。</summary>
    [Fact]
    public void R31_T03_T04_T05_MultiPrincipalDiscoveryAndDynamicAvailability_ShouldHold()
    {
        var b = new KernelRuntimeBuilder();
        var a = b.RegisterOwner(Ns, new("a"));
        var other = b.RegisterOwner(Ns, new("b"));
        var ext = b.RegisterExternalPrincipal(Ns, new("ext"));
        var outsider = b.RegisterExternalPrincipal(Ns, new("outsider"));
        var enabled = b.RegisterState(a, new("enabled"), EncodeInt(0), IntegerState);
        var set = b.RegisterTransaction(a, Ns, new("set"), (ctx, x) =>
        {
            ctx.Write(enabled, x);
            return x;
        }, TransactionPermissions.ExternalExecutable, RequiredInt);
        var action = b.RegisterTransaction(a, Ns, new("gated_action"), (_, x) => x, TransactionPermissions.All, RequiredInt);
        var query = b.RegisterQuery(a, Ns, new("status_q"), (ctx, _) => ctx.Read(enabled), ReadInt);
        Assert.Throws<ArgumentOutOfRangeException>(() => b.Export(action, new((ExportVisibility)999)));
        b.Export(action, new(Availability: (view, context) =>
            context.RequestedMode != CapabilityAccessModes.Predict && view.Read(enabled).AsInt() == 1));
        b.Export(query, new(ExportVisibility.RuntimeOwners));
        b.GrantAccess(action, CallerPrincipal.FromExternal(ext), CapabilityAccessModes.Execute);
        b.GrantAccess(action, CallerPrincipal.FromOwner(other), CapabilityAccessModes.Invoke);
        b.GrantAccess(action, CallerPrincipal.FromOwner(other), CapabilityAccessModes.Schedule);
        b.GrantAccess(action, CallerPrincipal.FromOwner(other), CapabilityAccessModes.Predict);
        b.GrantAccess(query, CallerPrincipal.FromExternal(ext), CapabilityAccessModes.Query);

        using var rt = b.Build();
        var caller = rt.CreateClient(ext);
        Assert.Empty(rt.CreateClient(outsider).Discover().Exports);
        var closed = caller.Discover();
        Assert.Equal(rt.Revision, closed.Revision);
        Assert.Equal(rt.Now, closed.Now);
        Assert.Equal(query, Assert.Single(closed.Exports).Query);
        Assert.Equal(CapabilityAccessModes.Query, closed.Exports[0].AllowedModes);
        Assert.DoesNotContain(typeof(ExportDescriptor).GetProperties(), p =>
            typeof(Delegate).IsAssignableFrom(p.PropertyType) || p.PropertyType == typeof(string));
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(ExecuteStatus.Committed, rt.Execute(rt.CreateClient(a), set, EncodeInt(1)).Status);
            var visible = caller.Discover();
            Assert.Equal(2, visible.Exports.Count);
            Assert.Equal(action, visible.Exports[0].Transaction);
            Assert.Equal(query, visible.Exports[1].Query);
            Assert.Equal(CapabilityAccessModes.Execute, visible.Exports[0].AllowedModes);
            Assert.Throws<NotSupportedException>(() => ((IList<ExportDescriptor>)visible.Exports).Clear());
            var ownerView = rt.CreateClient(other).Discover();
            Assert.Equal(action, ownerView.Exports[0].Transaction);
            Assert.Equal(CapabilityAccessModes.Invoke | CapabilityAccessModes.Schedule, ownerView.Exports[0].AllowedModes);
            Assert.Equal(CapabilityAccessModes.Query, ownerView.Exports[1].AllowedModes);
            Assert.Equal(query, Assert.Single(rt.CreateClient(other).Discover(CapabilityAccessModes.Query).Exports).Query);
            Assert.Equal(ExecuteStatus.Committed, rt.Execute(rt.CreateClient(a), set, EncodeInt(0)).Status);
            Assert.Empty(caller.Discover(CapabilityAccessModes.Execute).Exports);
            Assert.Equal(2, rt.TransactionDefinitionCount);
            Assert.Equal(1, rt.QueryDefinitionCount);
            Assert.Equal(2, rt.ExportCount);
        }
    }

    /// <summary>同一能力的所有调用者共用严格内容验证。测试协议依次包含枚举、范围、备注长度、项目数。</summary>
    [Fact]
    public void R31_T06_OneContractRejectsMalformedInputsBeforeHandler()
    {
        var b = new KernelRuntimeBuilder();
        var owner = b.RegisterOwner(Ns, new("owner"));
        var ext = b.RegisterExternalPrincipal(Ns, new("ext"));
        var key = b.RegisterState(owner, new("sum"), EncodeInt(50), IntegerState);
        int calls = 0;
        bool Validate(EncodedValue value) => value.ToArray() is [1 or 2, >= 1 and <= 100, >= 1 and <= 16, >= 1 and <= 3];
        var apply = b.RegisterTransaction(owner, Ns, new("apply"), (ctx, arg) =>
        {
            calls++;
            var bytes = arg.ToArray();
            var result = EncodeInt(ctx.Read(key).AsInt() + (bytes[0] == 1 ? bytes[1] : -bytes[1]));
            ctx.Write(key, result);
            return result;
        }, TransactionPermissions.All, new(RejectionPolicy.MustSucceed, Validate, FourBytes));
        b.Export(apply, new());
        b.GrantAccess(apply, CallerPrincipal.FromExternal(ext), CapabilityAccessModes.Execute | CapabilityAccessModes.Schedule);
        using var rt = b.Build();
        var client = rt.CreateClient(ext);
        byte[][] invalid = [[], [1], [1, 2, 3], [1, 2, 3, 1, 2], [0, 2, 3, 1], [3, 2, 3, 1], [1, 0, 1, 1],
            [1, 101, 1, 1], [1, 1, 0, 1], [1, 1, 17, 1], [1, 1, 1, 0], [1, 1, 1, 4]];
        foreach (var bytes in invalid)
        {
            var value = EncodedValue.CopyFrom(bytes);
            var rejected = rt.Execute(client, apply, value);
            Assert.Equal(ExecuteStatus.Rejected, rejected.Status);
            Assert.Null(rejected.WorkId);
            Assert.Equal(AdmissionStatus.Rejected, rt.Schedule(client, apply, value, Minutes(1)).Status);
            Assert.Equal(ExecuteStatus.Rejected, rt.Execute(rt.CreateClient(owner), apply, value).Status);
        }

        Assert.Equal(0, calls);
        Assert.Equal(Revision.Zero, rt.Revision);
        Assert.Equal(50, rt.GetSnapshot().Read(key).AsInt());
        var added = rt.Execute(client, apply, EncodedValue.CopyFrom([1, 20, 1, 1]));
        Assert.Equal(ExecuteStatus.Committed, added.Status);
        Assert.Equal(70, added.Result!.AsInt());
        Assert.Equal(1, calls);
        var subtracted = rt.Execute(rt.CreateClient(owner), apply, EncodedValue.CopyFrom([2, 20, 1, 1]));
        Assert.Equal(ExecuteStatus.Committed, subtracted.Status);
        Assert.Equal(50, subtracted.Result!.AsInt());
        Assert.Equal(2, calls);
    }

    /// <summary>外部并发读取固定在已提交根，事务内部和嵌套查询读取同一草稿，越权及跨线程访问无数据泄漏。</summary>
    [Fact]
    public async Task R31_T07_ExternalAndInTransactionQueries_ShouldBeIsolatedConcurrentAndReadOnly()
    {
        var t0 = Minutes(10);
        var b = new KernelRuntimeBuilder(new() { InitialInstant = t0 });
        var owner = b.RegisterOwner(Ns, new("a"));
        var other = b.RegisterOwner(Ns, new("b"));
        var ext = b.RegisterExternalPrincipal(Ns, new("ext"));
        var outsider = b.RegisterExternalPrincipal(Ns, new("outsider"));
        var val = b.RegisterState(owner, new("value"), EncodeInt(100), IntegerState);
        var enabled = b.RegisterState(owner, new("enabled"), EncodeInt(1), IntegerState);
        QueryContext? escaped = null;
        var read = b.RegisterQuery(owner, Ns, new("read"), (ctx, _) =>
        {
            escaped = ctx;
            return ctx.Read(val);
        }, ReadInt);
        b.Export(read, new(Availability: (view, _) => view.Read(enabled).AsInt() == 1));
        b.GrantAccess(read, CallerPrincipal.FromExternal(ext), CapabilityAccessModes.Query);
        b.GrantAccess(read, CallerPrincipal.FromOwner(other), CapabilityAccessModes.Query);
        var nested = b.RegisterQuery(other, Ns, new("nested"), (ctx, x) => ctx.Query(read, x).Result!, ReadInt);
        b.Export(nested, new());
        b.GrantAccess(nested, CallerPrincipal.FromOwner(owner), CapabilityAccessModes.Query);
        var crossed = b.RegisterQuery(owner, Ns, new("cross"), (ctx, x) =>
        {
            Exception? backgroundError = null;
            using var done = new ManualResetEventSlim();
            _ = Task.Run(() =>
            {
                try { ctx.Read(val); }
                catch (Exception ex) { backgroundError = ex; }
                finally { done.Set(); }
            });
            done.Wait();
            Assert.IsType<InvalidOperationException>(backgroundError);
            return x;
        }, ReadInt);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int observed = -1;
        var write = b.RegisterTransaction(owner, Ns, new("write"), (ctx, x) =>
        {
            ctx.Write(val, x);
            var draft = ctx.Query(read, x);
            Assert.Equal(QueryStatus.Succeeded, draft.Status);
            observed = draft.Result!.AsInt();
            Assert.Equal(x.AsInt(), ctx.Query(nested, x).Result!.AsInt());
            entered.TrySetResult();
            release.Wait();
            return x;
        }, TransactionPermissions.ExternalExecutable, RequiredInt);
        var change = b.RegisterTransaction(owner, Ns, new("enable"), (ctx, x) =>
        {
            ctx.Write(enabled, x);
            return x;
        }, TransactionPermissions.ExternalExecutable, RequiredInt);

        using var rt = b.Build();
        var local = rt.CreateClient(owner);
        var client = rt.CreateClient(ext);
        var arg = EncodeInt(0);
        using var barrier = new Barrier(4);
        var reads = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            barrier.SignalAndWait();
            return client.Query(read, arg);
        })).ToArray();
        Assert.All(await Task.WhenAll(reads), result =>
        {
            Assert.Equal(QueryStatus.Succeeded, result.Status);
            Assert.Equal(100, result.Result!.AsInt());
            Assert.Equal(t0, result.Now);
            Assert.Equal(Revision.Zero, result.Revision);
        });
        Assert.Equal(Revision.Zero, rt.Revision);
        Assert.Equal(t0, rt.Now);
        Assert.Empty(rt.GetPendingWorkSnapshot());
        Assert.NotNull(escaped);
        Assert.Throws<InvalidOperationException>(() => escaped.Read(val));
        Assert.Throws<InvalidOperationException>(() => escaped.Now);
        Assert.Equal(QueryStatus.Faulted, local.Query(crossed, arg).Status);
        Assert.Equal(QueryStatus.Unauthorized, rt.CreateClient(outsider).Query(read, arg).Status);
        Assert.Equal(QueryStatus.InvalidInput, client.Query(read, EncodedValue.CopyFrom([])).Status);
        var writing = Task.Run(() => rt.Execute(local, write, EncodeInt(250)));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var during = client.Query(read, arg);
            Assert.Equal(QueryStatus.Succeeded, during.Status);
            Assert.Equal(100, during.Result!.AsInt());
        }
        finally
        {
            release.Set();
        }

        Assert.Equal(ExecuteStatus.Committed, (await writing.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.Equal(250, observed);
        Assert.Equal(250, client.Query(read, arg).Result!.AsInt());
        Assert.Equal(ExecuteStatus.Committed, rt.Execute(local, change, arg).Status);
        Assert.Equal(QueryStatus.NotAvailable, client.Query(read, arg).Status);
        Assert.Equal(QueryStatus.NotAvailable, local.Query(read, arg).Status);
    }

    /// <summary>权限取交集，泄露的私有句柄不能越权调用或调度，所有者组不隐含预测及外部授权。</summary>
    [Fact]
    public void R31_A01_A02_A03_TriggerPermissionIntersectionLeakedHandleAndVisibilityRules_ShouldHold()
    {
        var b = new KernelRuntimeBuilder();
        var a = b.RegisterOwner(Ns, new("a"));
        var other = b.RegisterOwner(Ns, new("b"));
        var ext = b.RegisterExternalPrincipal(Ns, new("ext"));
        var keyA = b.RegisterState(a, new("a"), EncodeInt(0), IntegerState);
        var keyB = b.RegisterState(other, new("b"), EncodeInt(0), IntegerState);
        int invokeOnlyCalls = 0, privateCalls = 0;
        var invokeOnly = b.RegisterTransaction(a, Ns, new("invoke_only"), (ctx, x) =>
        {
            invokeOnlyCalls++;
            ctx.Write(keyA, x);
            return x;
        }, TransactionPermissions.InternalInvokable, RequiredInt);
        b.Export(invokeOnly, new());
        b.GrantAccess(invokeOnly, CallerPrincipal.FromExternal(ext), CapabilityAccessModes.Execute | CapabilityAccessModes.Invoke);
        var hidden = b.RegisterTransaction(a, Ns, new("private"), (_, x) =>
        {
            privateCalls++;
            return x;
        }, TransactionPermissions.All, RequiredInt);
        var shared = b.RegisterTransaction(a, Ns, new("shared"), (ctx, x) =>
        {
            ctx.Write(keyA, x);
            return x;
        }, TransactionPermissions.ExternalExecutable | TransactionPermissions.InternalInvokable |
            TransactionPermissions.Predictable, RequiredInt);
        b.Export(shared, new(ExportVisibility.RuntimeOwners));
        var exploit = b.RegisterTransaction(other, Ns, new("exploit"), (ctx, x) =>
        {
            ctx.Write(keyB, EncodeInt(555));
            if (x.AsInt() == 1)
            {
                Assert.Throws<UnauthorizedAccessException>(() => ctx.Schedule(hidden, x, ctx.Now));
            }
            else
            {
                Assert.Throws<UnauthorizedAccessException>(() => ctx.Invoke(hidden, x));
            }

            return x;
        }, TransactionPermissions.ExternalExecutable, RequiredInt);
        using var rt = b.Build();
        var owner = rt.CreateClient(other);
        var client = rt.CreateClient(ext);
        var descriptor = Assert.Single(client.Discover().Exports);
        Assert.Equal(invokeOnly, descriptor.Transaction);
        Assert.Equal(CapabilityAccessModes.Invoke, descriptor.AllowedModes);
        Assert.Equal(ExecuteStatus.Rejected, rt.Execute(client, invokeOnly, EncodeInt(7)).Status);
        Assert.Equal(0, invokeOnlyCalls);
        foreach (var caller in new[] { owner, client })
        {
            Assert.Equal(ExecuteStatus.Rejected, rt.Execute(caller, hidden, EncodeInt(1)).Status);
            Assert.Equal(AdmissionStatus.Rejected, rt.Schedule(caller, hidden, EncodeInt(1), Minutes(1)).Status);
        }

        foreach (var attempt in new[] { 0, 1 })
        {
            var failed = rt.Execute(owner, exploit, EncodeInt(attempt));
            Assert.Equal(ExecuteStatus.Faulted, failed.Status);
            Assert.Equal(0, rt.GetSnapshot().Read(keyB).AsInt());
            Assert.True(rt.TryClearFault(out _));
            Assert.Equal(CancelStatus.Cancelled, rt.Cancel(owner, failed.WorkId!.Value).Status);
        }

        Assert.Equal(0, privateCalls);
        var visible = Assert.Single(owner.Discover().Exports);
        Assert.Equal(shared, visible.Transaction);
        Assert.Equal(CapabilityAccessModes.Execute | CapabilityAccessModes.Invoke, visible.AllowedModes);
        Assert.Equal(ExecuteStatus.Committed, rt.Execute(owner, shared, EncodeInt(12)).Status);
        Assert.Equal(ExecuteStatus.Rejected, rt.Execute(client, shared, EncodeInt(99)).Status);
        Assert.Equal(12, rt.GetSnapshot().Read(keyA).AsInt());
    }

    /// <summary>嵌套时直接调用者随帧变化，来源始终为真实外部主体，跨实例代理及句柄无效。</summary>
    [Fact]
    public void R31_A04_ChainedInvokeFrameProvenanceAndCrossRuntimeRejection_ShouldHold()
    {
        var b = new KernelRuntimeBuilder();
        var a = b.RegisterOwner(Ns, new("a"));
        var middle = b.RegisterOwner(Ns, new("b"));
        var c = b.RegisterOwner(Ns, new("c"));
        var ext = b.RegisterExternalPrincipal(Ns, new("ext"));
        var original = CallerPrincipal.FromExternal(ext);
        var fromA = CallerPrincipal.FromOwner(a);
        var fromB = CallerPrincipal.FromOwner(middle);
        var frames = new List<(OwnerId, CallerPrincipal, CallerPrincipal, int)>();
        void Observe(TransactionContext ctx) => frames.Add((ctx.Owner, ctx.Caller, ctx.Origin, ctx.CallDepth));
        var last = b.RegisterTransaction(c, Ns, new("c"), (ctx, x) =>
        {
            Observe(ctx);
            return EncodeInt(x.AsInt() + 100);
        }, TransactionPermissions.InternalInvokable, RequiredInt);
        var second = b.RegisterTransaction(middle, Ns, new("b"), (ctx, x) =>
        {
            Observe(ctx);
            var r = ctx.Invoke(last, EncodeInt(x.AsInt() + 10)).RequiredResult();
            Observe(ctx);
            return r;
        }, TransactionPermissions.InternalInvokable, RequiredInt);
        var first = b.RegisterTransaction(a, Ns, new("a"), (ctx, x) =>
        {
            Observe(ctx);
            Assert.Equal(InvokeStatus.Unauthorized, ctx.Invoke(last, x).Status);
            var r = ctx.Invoke(second, EncodeInt(x.AsInt() + 1)).RequiredResult();
            Observe(ctx);
            return r;
        }, TransactionPermissions.ExternalExecutable, RequiredInt);
        b.Export(first, new());
        b.Export(second, new());
        b.Export(last, new());
        b.GrantAccess(first, original, CapabilityAccessModes.Execute);
        b.GrantAccess(second, fromA, CapabilityAccessModes.Invoke);
        b.GrantAccess(last, fromB, CapabilityAccessModes.Invoke);
        using var rt = b.Build();
        var client = rt.CreateClient(ext);
        var result = rt.Execute(client, first, EncodeInt(1));
        Assert.Equal(ExecuteStatus.Committed, result.Status);
        Assert.Equal(112, result.Result!.AsInt());
        Assert.Equal([(a, original, original, 1), (middle, fromA, original, 2), (c, fromB, original, 3),
            (middle, fromA, original, 2), (a, original, original, 1)], frames);
        var foreign = new KernelRuntimeBuilder();
        var different = foreign.RegisterOwner(Ns, new("a"));
        var handle = foreign.RegisterTransaction(different, Ns, new("a"), (_, x) => x,
            TransactionPermissions.ExternalExecutable, RequiredInt);
        foreign.Export(handle, new());
        using var rt2 = foreign.Build();
        var wrong = rt2.CreateClient(different);
        Assert.Equal(ExecuteStatus.Rejected, rt.Execute(wrong, first, EncodeInt(1)).Status);
        Assert.Equal(ExecuteStatus.Rejected, rt.Execute(client, handle, EncodeInt(1)).Status);
        Assert.Equal(ExecuteStatus.Rejected, rt.Execute(client, default, EncodeInt(1)).Status);
        Assert.Equal(CancelStatus.Invalid, rt.Cancel(wrong, result.WorkId!.Value).Status);
    }

    /// <summary>其他所有者的私有预测禁止规划；授权预测在演化后不可用则跳过，延迟任务按原策略消费。</summary>
    [Fact]
    public void R31_A05_PredictionAuthCrossOwnerSafeSkipScheduleDoubleCheckAndCancelAuth_ShouldHold()
    {
        var t5 = Minutes(5);
        var t10 = Minutes(10);
        var invalid = new KernelRuntimeBuilder();
        var x = invalid.RegisterOwner(Ns, new("x"));
        var y = invalid.RegisterOwner(Ns, new("y"));
        var hidden = invalid.RegisterTransaction(x, Ns, new("hidden"), (_, arg) => arg,
            TransactionPermissions.Predictable, RequiredInt);
        invalid.RegisterPrediction(y, (_, _, _) => [PredictionCandidate.Create(t5, hidden, EncodeInt(1))]);
        using var invalidRuntime = invalid.Build();
        Assert.Equal(ExecutionStopReason.Faulted, invalidRuntime.AdvanceTo(t10).StopReason);
        Assert.Equal(LogicalInstant.Zero, invalidRuntime.Now);

        var b = new KernelRuntimeBuilder();
        var a = b.RegisterOwner(Ns, new("a"));
        var other = b.RegisterOwner(Ns, new("b"));
        var ext = b.RegisterExternalPrincipal(Ns, new("ext"));
        var bystander = b.RegisterExternalPrincipal(Ns, new("bystander"));
        var open = b.RegisterState(a, new("open"), EncodeInt(1), IntegerState);
        int predictions = 0, scheduled = 0;
        var predicted = b.RegisterTransaction(a, Ns, new("predicted"), (_, arg) =>
        {
            predictions++;
            return arg;
        }, TransactionPermissions.Predictable | TransactionPermissions.Schedulable, ConsumableInt);
        var later = b.RegisterTransaction(a, Ns, new("later"), (_, arg) =>
        {
            scheduled++;
            return arg;
        }, TransactionPermissions.Schedulable, ConsumableInt);
        var set = b.RegisterTransaction(a, Ns, new("set"), (ctx, arg) =>
        {
            ctx.Write(open, arg);
            return arg;
        }, TransactionPermissions.ExternalExecutable, RequiredInt);
        var gate = new CapabilityExposure(Availability: (view, _) => view.Read(open).AsInt() == 1);
        b.Export(predicted, gate);
        b.Export(later, gate);
        b.GrantAccess(predicted, CallerPrincipal.FromOwner(other), CapabilityAccessModes.Predict);
        b.GrantAccess(later, CallerPrincipal.FromExternal(ext), CapabilityAccessModes.Schedule);
        b.RegisterEvolution(a, (ctx, interval) =>
        {
            if (interval.End == t5) ctx.Write(open, EncodeInt(0));
        });
        b.RegisterPrediction(other, (_, now, horizon) =>
            now < t5 && t5 <= horizon ? [PredictionCandidate.Create(t5, predicted, EncodeInt(1))] : []);
        using var rt = b.Build();
        var client = rt.CreateClient(ext);
        var at5 = rt.Schedule(client, later, EncodeInt(1), t5);
        var at10 = rt.Schedule(client, later, EncodeInt(2), t10);
        Assert.Equal(AdmissionStatus.Accepted, at5.Status);
        Assert.Equal(AdmissionStatus.Accepted, at10.Status);
        var descriptor = rt.GetPendingWorkSnapshot().First(d => d.Id == at5.WorkId!.Value);
        Assert.Equal(CallerPrincipal.FromExternal(ext), descriptor.Issuer.Principal);
        Assert.Equal(CallerPrincipal.FromExternal(ext), descriptor.Issuer.Origin);
        Assert.Equal(later, descriptor.Transaction);
        Assert.Equal(CancelStatus.Unauthorized, rt.Cancel(rt.CreateClient(bystander), at10.WorkId!.Value).Status);
        Assert.Equal(CancelStatus.Cancelled, rt.Cancel(client, at10.WorkId!.Value).Status);
        var advance = rt.AdvanceTo(t5);
        Assert.Equal(ExecutionStopReason.Completed, advance.StopReason);
        Assert.Equal(t5, rt.Now);
        Assert.Equal(RuntimeStatus.Running, rt.Status);
        Assert.Equal(0, predictions);
        Assert.Equal(0, scheduled);
        Assert.Contains(advance.Commits, c => c.Source == CommitSource.RejectionSettlement && c.Rejection!.Code == "CAPABILITY_UNAVAILABLE");
        Assert.Equal(AdmissionStatus.Rejected, rt.Schedule(client, later, EncodeInt(3), t10).Status);
        Assert.Equal(ExecuteStatus.Committed, rt.Execute(rt.CreateClient(a), set, EncodeInt(1)).Status);
        Assert.Equal(AdmissionStatus.Accepted, rt.Schedule(client, later, EncodeInt(4), t10).Status);
        var cancel = Assert.Single(typeof(KernelRuntime).GetMethods(), m => m.Name == nameof(KernelRuntime.Cancel));
        var parameters = cancel.GetParameters();
        Assert.Equal(2, parameters.Length);
        Assert.Equal(typeof(RuntimeClient), parameters[0].ParameterType);
        Assert.False(parameters[0].HasDefaultValue);
    }

    /// <summary>已发现的工具失效后，所有者自调用也受门控。必要工作、越权和协议投毒不得消费。</summary>
    [Fact]
    public void R31_A06_A07_A08_NoToctouOwnerGatedPoisonOverridesRejectionAndOverrideGuard_ShouldHold()
    {
        var b = new KernelRuntimeBuilder();
        var a = b.RegisterOwner(Ns, new("a"));
        var other = b.RegisterOwner(Ns, new("b"));
        var ext = b.RegisterExternalPrincipal(Ns, new("ext"));
        var available = b.RegisterState(a, new("available"), EncodeInt(1), IntegerState);
        var counter = b.RegisterState(a, new("counter"), EncodeInt(0), IntegerState);
        var forbidden = b.RegisterState(other, new("other"), EncodeInt(0), IntegerState);
        int calls = 0;
        var target = b.RegisterTransaction(a, Ns, new("target"), (ctx, value) =>
        {
            calls++;
            var next = EncodeInt(ctx.Read(counter).AsInt() + value.AsInt());
            ctx.Write(counter, next);
            return next;
        }, TransactionPermissions.All, ConsumableInt);
        var required = b.RegisterTransaction(a, Ns, new("required"), (_, value) => value,
            TransactionPermissions.ExternalExecutable, RequiredInt);
        var gate = new CapabilityExposure(Availability: (view, _) => view.Read(available).AsInt() == 1);
        b.Export(target, gate);
        b.Export(required, gate);
        b.GrantAccess(target, CallerPrincipal.FromExternal(ext), CapabilityAccessModes.Execute | CapabilityAccessModes.Schedule);
        b.GrantAccess(target, CallerPrincipal.FromOwner(other), CapabilityAccessModes.Schedule);
        b.GrantAccess(required, CallerPrincipal.FromExternal(ext), CapabilityAccessModes.Execute);
        var close = b.RegisterTransaction(a, Ns, new("close"), (ctx, arg) =>
        {
            Assert.Equal(InvokeStatus.InvalidInput, ctx.Invoke(target, EncodedValue.CopyFrom([])).Status);
            Assert.Equal(5, ctx.Invoke(target, EncodeInt(5)).RequiredResult().AsInt());
            ctx.Write(available, EncodeInt(0));
            Assert.Equal(InvokeStatus.NotAvailable, ctx.Invoke(target, EncodeInt(10)).Status);
            Assert.Empty(ctx.Discover(CapabilityAccessModes.Execute).Exports);
            return arg;
        }, TransactionPermissions.ExternalExecutable, RequiredInt);
        var poison = b.RegisterTransaction(a, Ns, new("poison"), (ctx, value) =>
        {
            Assert.Throws<TransactionRejectedException>(() => ctx.Reject("SOFT_REJECT", "would consume"));
            Assert.Throws<UnauthorizedAccessException>(() => ctx.Write(forbidden, value));
            return value;
        }, TransactionPermissions.ExternalExecutable, ConsumableInt);
        var illegal = b.RegisterTransaction(other, Ns, new("illegal"), (ctx, value) =>
        {
            Assert.Throws<UnauthorizedAccessException>(() =>
                ctx.Schedule(target, value, Minutes(1), RejectionPolicy.MustSucceed));
            return value;
        }, TransactionPermissions.ExternalExecutable, RequiredInt);
        using var rt = b.Build();
        var owner = rt.CreateClient(a);
        var client = rt.CreateClient(ext);
        var caller = rt.CreateClient(other);
        Assert.Contains(client.Discover().Exports, d => d.Transaction == target);
        Assert.Equal(ExecuteStatus.Committed, rt.Execute(owner, close, EncodeInt(1)).Status);
        Assert.Equal(1, calls);
        foreach (var source in new[] { client, owner })
        {
            Assert.Empty(source.Discover().Exports);
            var stale = rt.Execute(source, target, EncodeInt(99));
            Assert.Equal(ExecuteStatus.Rejected, stale.Status);
            Assert.Equal("CAPABILITY_UNAVAILABLE", stale.Rejection!.Code);
            Assert.Equal(1, calls);
            Assert.Equal(RuntimeStatus.Running, rt.Status);
        }

        foreach (var failed in new[] { (client, required), (owner, poison) })
        {
            var failure = rt.Execute(failed.Item1, failed.Item2, EncodeInt(1));
            Assert.Equal(ExecuteStatus.Faulted, failure.Status);
            Assert.Equal(RuntimeStatus.Faulted, rt.Status);
            Assert.Contains(rt.GetPendingWorkSnapshot(), d => d.Id == failure.WorkId!.Value);
            Assert.True(rt.TryClearFault(out _));
            Assert.Equal(CancelStatus.Cancelled, rt.CancelAsAdmin(failure.WorkId!.Value).Status);
        }

        Assert.Equal(AdmissionStatus.Rejected, rt.Schedule(caller, target, EncodeInt(1), Minutes(1), RejectionPolicy.MustSucceed).Status);
        Assert.Equal(AdmissionStatus.Rejected, rt.Schedule(client, target, EncodeInt(1), Minutes(1), RejectionPolicy.MustSucceed).Status);
        var bad = rt.Execute(caller, illegal, EncodeInt(1));
        Assert.Equal(ExecuteStatus.Faulted, bad.Status);
        Assert.True(rt.TryClearFault(out _));
        Assert.Equal(CancelStatus.Cancelled, rt.Cancel(caller, bad.WorkId!.Value).Status);
    }

    /// <summary>宿主从发现到命令再到查询采用真实外部授权，输出编码故障发生在变更之后也必须完整回滚。</summary>
    [Fact]
    public async Task R31_E01_E02_ExternalPrincipalEndToEndAndResultCodecFailureRollback_ShouldHold()
    {
        var b = new KernelRuntimeBuilder();
        var owner = b.RegisterOwner(Ns, new("owner"));
        var ext = b.RegisterExternalPrincipal(Ns, new("ext"));
        bool IsBox(EncodedValue bytes) => bytes.Length >= 5;
        var key = b.RegisterState(owner, new("box"), EncodedValue.CopyFrom([10, .. "init"u8]), new(IsBox));
        bool fail = false;
        int calls = 0;
        var append = b.RegisterTransaction(owner, Ns, new("append_item"), (ctx, value) =>
        {
            calls++;
            byte[] raw = ctx.Read(key).ToArray();
            raw[0]++;
            var updated = EncodedValue.CopyFrom([.. raw, (byte)',', .. value.ToArray()]);
            ctx.Write(key, updated);
            return fail ? throw new InvalidOperationException("Injected output encoding failure.") : updated;
        }, TransactionPermissions.ExternalExecutable, new(RejectionPolicy.Consumable, bytes => bytes.Length is >= 1 and <= 32, IsBox));
        var read = b.RegisterQuery(owner, Ns, new("read_box"), (ctx, _) => ctx.Read(key), new(FourBytes, IsBox));
        b.Export(append, new());
        b.Export(read, new());
        b.GrantAccess(append, CallerPrincipal.FromExternal(ext), CapabilityAccessModes.Execute);
        b.GrantAccess(read, CallerPrincipal.FromExternal(ext), CapabilityAccessModes.Query);
        using var rt = b.Build();
        var client = rt.CreateClient(ext);
        using var host = new BoundedKernelHost(rt, autoDrive: true);
        var catalog = client.Discover();
        Assert.Equal(2, catalog.Exports.Count);
        Assert.Equal(append, catalog.Exports[0].Transaction);
        Assert.Equal(read, catalog.Exports[1].Query);
        var invalid = await host.SubmitExecuteAsync(client, append, EncodedValue.CopyFrom([]));
        Assert.Equal(ExecuteStatus.Rejected, invalid.Status);
        Assert.Equal(0, calls);
        var success = await host.SubmitExecuteAsync(client, append, EncodedValue.CopyFrom("hello"u8));
        Assert.Equal(ExecuteStatus.Committed, success.Status);
        Assert.Equal(1, calls);
        Assert.Equal(11, success.Result!.ToArray()[0]);
        var query = client.Query(read, EncodeInt(0));
        Assert.Equal(QueryStatus.Succeeded, query.Status);
        Assert.Equal(success.Result.ToArray(), query.Result!.ToArray());
        var before = host.GetSnapshot().Revision;
        fail = true;
        var failed = await host.SubmitExecuteAsync(client, append, EncodedValue.CopyFrom("must_rollback"u8));
        Assert.Equal(ExecuteStatus.Faulted, failed.Status);
        Assert.Equal(RuntimeStatus.Faulted, host.Status);
        Assert.Equal(2, calls);
        var after = host.GetSnapshot().Read(key).ToArray();
        Assert.Equal(11, after[0]);
        Assert.Equal(["init", "hello"], Encoding.UTF8.GetString(after[1..]).Split(','));
        Assert.Equal(before.Value + 1, host.GetSnapshot().Revision.Value);
    }
}
