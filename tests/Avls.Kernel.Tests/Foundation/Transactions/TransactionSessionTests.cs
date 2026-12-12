// ============================================================================
// 模块分层：Test - K0 Foundation.Transactions 反例与会话契约测试（Avls.Kernel.Tests.Foundation.Transactions）
// 文件职责：覆盖核心反例矩阵 F01–F08、F23（计数/版本/序列溢出保护）与 F24（TransactionValidationView
//           只读约束及违例投毒），验证单根原子提交、调用帧切换与投毒不可逆回滚。
// ============================================================================

using System.Reflection;
using System.Text;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;

using static Avls.Kernel.Tests.Foundation.Primitives.BinaryFixture;

namespace Avls.Kernel.Tests.Foundation.Transactions;

/// <summary>
/// 针对 <see cref="TransactionSession"/>、<see cref="TransactionContext"/> 与
/// <see cref="TransactionValidationView"/> 的契约与反例测试套件（F01–F08, F23, F24）。
/// </summary>
public sealed class TransactionSessionTests
{
    private sealed class TestWorkIssuer : IWorkSerialIssuer
    {
        private long _nextSerial;

        /// <summary>为单个测试作用域构造可设置起点的序列发行器。</summary>
        /// <param name="scope">测试运行实例。</param>
        /// <param name="startAfter">已消耗序号，允许测试最大值。</param>
        public TestWorkIssuer(RuntimeScopeToken scope, long startAfter = 0)
        {
            Scope = scope;
            _nextSerial = startAfter;
        }

        /// <summary>所有工作号共享的测试作用域。</summary>
        public RuntimeScopeToken Scope { get; }

        /// <inheritdoc/>
        public WorkId AllocateWorkId()
        {
            if (_nextSerial == long.MaxValue)
            {
                throw new OverflowException("WorkId serial overflowed Int64.MaxValue.");
            }

            _nextSerial = checked(_nextSerial + 1);
            return new WorkId(Scope, _nextSerial);
        }
    }

    private sealed class MutableRecord
    {
        /// <summary>用于检查往返完整性的计数。</summary>
        public int Count { get; set; }
        /// <summary>用来模拟原地修改的可变列表。</summary>
        public List<string> Tags { get; set; } = [];
    }

    private sealed class FaultyCodec
    {
        /// <summary>在被调用者输出编码时注入故障。</summary>
        public bool ThrowOnEncode { get; set; }
        /// <summary>在返回值验证阶段注入故障。</summary>
        public bool ThrowOnDecode { get; set; }

        /// <summary>把可变测试对象变为独立缓冲区。</summary>
        /// <param name="value">测试对象。</param>
        /// <returns>本次编码的字节。</returns>
        public byte[] Encode(MutableRecord value)
        {
            if (ThrowOnEncode)
            {
                throw new InvalidOperationException("Simulated codec encode failure.");
            }

            return Encoding.UTF8.GetBytes($"{value.Count}|{string.Join(',', value.Tags)}");
        }

        /// <summary>按测试协议重建独立对象。</summary>
        /// <param name="payload">输入字节。</param>
        /// <returns>全新测试对象。</returns>
        public MutableRecord Decode(ReadOnlySpan<byte> payload)
        {
            if (ThrowOnDecode)
            {
                throw new InvalidOperationException("Simulated codec decode failure.");
            }

            var text = Encoding.UTF8.GetString(payload);
            var sep = text.IndexOf('|');
            var count = int.Parse(text[..sep]);
            var tagsStr = text[(sep + 1)..];
            var tags = string.IsNullOrEmpty(tagsStr) ? new List<string>() : [.. tagsStr.Split(',')];
            return new MutableRecord { Count = count, Tags = tags };
        }
    }

    private static (
        RuntimeScopeToken Scope,
        OwnerId OwnerA,
        OwnerId OwnerB,
        StateRegistry StateReg,
        TransactionRegistry TxReg,
        TestWorkIssuer Issuer) CreateHarness(string runtimeName = "same.runtime")
    {
        var scope = new RuntimeScopeToken(new RuntimeId(runtimeName));
        var ownerA = new OwnerId(scope, 1, new NamespaceId("domain"), new SymbolName("owner_a"));
        var ownerB = new OwnerId(scope, 2, new NamespaceId("domain"), new SymbolName("owner_b"));
        var stateReg = new StateRegistry(scope);
        var txReg = new TransactionRegistry(scope);
        var issuer = new TestWorkIssuer(scope);
        return (scope, ownerA, ownerB, stateReg, txReg, issuer);
    }

    private static CommitRoot CreateInitialRoot(RuntimeScopeToken scope, StateRegistry stateReg, TransactionRegistry txReg)
    {
        StateStore store = stateReg.FreezeAndCreateInitialStore();
        txReg.Freeze();
        return new CommitRoot(
            scope,
            new LogicalInstant(100),
            Revision.Zero,
            store,
            PendingWorkIndex.Empty(scope),
            orderSequence: 0,
            sameInstantWorkCount: 0,
            lastCommitRecord: null);
    }

    /// <summary>
    /// F01：验证具有完全相同 <see cref="RuntimeId"/> 与符号名称的两个独立运行实例，
    /// 其状态键、事务句柄与工作身份完全不可跨实例混用，任何尝试均投毒并保持零状态变更。
    /// </summary>
    [Fact]
    public void F01_CrossRuntimeIdentitiesWithIdenticalNames_ShouldPoisonAndMutateZeroState()
    {
        var hA = CreateHarness("shared.name");
        var hB = CreateHarness("shared.name");

        StateHandle keyA = hA.StateReg.Register(hA.OwnerA, new SymbolName("counter"), EncodeInt(10), IntegerState);
        StateHandle keyB = hB.StateReg.Register(hB.OwnerA, new SymbolName("counter"), EncodeInt(99), IntegerState);

        TransactionHandle txB = hB.TxReg.Register(
            hB.OwnerA,
            new NamespaceId("ns"),
            new SymbolName("inc"),
            (_, x) => EncodeInt(x.AsInt() + 1),
            TransactionPermissions.All,
            RequiredInt);

        CommitRoot rootA = CreateInitialRoot(hA.Scope, hA.StateReg, hA.TxReg);
        _ = CreateInitialRoot(hB.Scope, hB.StateReg, hB.TxReg);

        WorkId foreignWorkId = hB.Issuer.AllocateWorkId();

        // 1. 在实例 A 中尝试读取/写入实例 B 的 StateHandle，即便捕获异常也必须投毒会话。
        var sessionRead = new TransactionSession(rootA, rootA.Now, hA.Issuer, hA.TxReg, [], 64, 16);
        sessionRead.ExecuteInFrame(hA.OwnerA, ctx =>
        {
            ctx.Write(keyA, EncodeInt(20));
            Assert.Throws<ArgumentException>(() => ctx.Read(keyB).AsInt());
        });
        SessionFinalizeResult readRes = sessionRead.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, false);
        Assert.Equal(TransactionOutcome.Faulted, readRes.Outcome);
        Assert.Same(rootA, readRes.NewRoot);
        Assert.Equal(10, rootA.CreateSnapshot().Read(keyA).AsInt());

        // 2. 在实例 A 中尝试 Write 实例 B 的 StateHandle。
        var sessionWrite = new TransactionSession(rootA, rootA.Now, hA.Issuer, hA.TxReg, [], 64, 16);
        sessionWrite.ExecuteInFrame(hA.OwnerA, ctx =>
        {
            Assert.Throws<ArgumentException>(() => ctx.Write(keyB, EncodeInt(55)));
        });
        Assert.True(sessionWrite.IsPoisoned);
        Assert.Equal(TransactionOutcome.Faulted, sessionWrite.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, false).Outcome);

        // 3. 在实例 A 中尝试 Invoke / Schedule 实例 B 的 TransactionHandle 或 Cancel 实例 B 的 WorkId。
        var sessionHandle = new TransactionSession(rootA, rootA.Now, hA.Issuer, hA.TxReg, [], 64, 16);
        sessionHandle.ExecuteInFrame(hA.OwnerA, ctx =>
        {
            Assert.Throws<ArgumentException>(() => ctx.Invoke(txB, EncodeInt(1)));
            Assert.Throws<ArgumentException>(() => ctx.Schedule(txB, EncodeInt(1), ctx.Now));
            Assert.Throws<ArgumentException>(() => ctx.Cancel(foreignWorkId));
        });
        Assert.True(sessionHandle.IsPoisoned);
        SessionFinalizeResult handleRes = sessionHandle.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, false);
        Assert.Equal(TransactionOutcome.Faulted, handleRes.Outcome);
        Assert.Same(rootA, handleRes.NewRoot);
    }

    /// <summary>
    /// F02：验证多所有者通过同步 <c>Invoke</c> 联合修改各自状态时，单次顶层根原子提交且调用方执行帧完整恢复。
    /// </summary>
    [Fact]
    public void F02_MultiOwnerInvokeJointWrite_ShouldCommitAtomicallyAndRestoreCallerFrame()
    {
        var h = CreateHarness("f02.runtime");
        StateHandle keyA = h.StateReg.Register(h.OwnerA, new SymbolName("state_a"), EncodeInt(10), IntegerState);
        StateHandle keyB = h.StateReg.Register(h.OwnerB, new SymbolName("state_b"), EncodeInt(20), IntegerState);

        h.StateReg.GrantRead(keyA, h.OwnerB);
        TransactionHandle calleeHandle = h.TxReg.Register(
            h.OwnerB,
            new NamespaceId("ns"),
            new SymbolName("update_b"),
            (ctx, delta) =>
            {
                Assert.Equal(h.OwnerB, ctx.Owner);
                Assert.Equal(2, ctx.CallDepth);
                // 被调用方可在 Current 看到调用方本事务内的未提交写入，同时 ReadBefore 仍看到基线值。
                Assert.Equal(10, ctx.ReadBefore(keyA).AsInt());
                Assert.Equal(15, ctx.Read(keyA).AsInt());
                int nextB = ctx.Read(keyB).AsInt() + delta.AsInt();
                ctx.Write(keyB, EncodeInt(nextB));
                return EncodeInt(nextB);
            },
            TransactionPermissions.InternalInvokable,
            RequiredInt);
        h.TxReg.Export(calleeHandle, new CapabilityExposure(ExportVisibility.RuntimeOwners));

        CommitRoot root0 = CreateInitialRoot(h.Scope, h.StateReg, h.TxReg);
        var session = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16);

        int observedReturnedB = 0;
        session.ExecuteInFrame(h.OwnerA, ctx =>
        {
            Assert.Equal(h.OwnerA, ctx.Owner);
            Assert.Equal(1, ctx.CallDepth);
            ctx.Write(keyA, EncodeInt(15));

            observedReturnedB = ctx.Invoke(calleeHandle, EncodeInt(30)).RequiredResult().AsInt();

            // 调用返回后必须恢复 OwnerA 执行帧与调用深度，且可继续写入 OwnerA 状态。
            Assert.Equal(h.OwnerA, ctx.Owner);
            Assert.Equal(1, ctx.CallDepth);
            ctx.Write(keyA, EncodeInt(ctx.Read(keyA).AsInt() + observedReturnedB));
        });

        SessionFinalizeResult result = session.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, true);
        Assert.Equal(TransactionOutcome.Committed, result.Outcome);
        Assert.Equal(50, observedReturnedB);
        Assert.Equal(new Revision(1), result.NewRoot.Revision);

        StateSnapshot snap = result.NewRoot.CreateSnapshot();
        Assert.Equal(65, snap.Read(keyA).AsInt());
        Assert.Equal(50, snap.Read(keyB).AsInt());
        Assert.Equal(new Revision(1), snap.GetLastWriteRevision(keyA));
        Assert.Equal(new Revision(1), snap.GetLastWriteRevision(keyB));
    }

    /// <summary>
    /// F03：验证非所有者写入、读取未授权槽位、暂停帧/已退出帧逃逸上下文及跨线程访问上下文，
    /// 即使被业务代码 <c>catch</c> 也全部不可逆地投毒顶层事务。
    /// </summary>
    [Fact]
    public void F03_UnauthorizedWriteEscapedContextAndCrossThread_ShouldPoisonEvenWhenCaught()
    {
        var h = CreateHarness("f03.runtime");
        StateHandle keyA = h.StateReg.Register(h.OwnerA, new SymbolName("a_val"), EncodeInt(1), IntegerState);
        StateHandle secretB = h.StateReg.Register(h.OwnerB, new SymbolName("b_secret"), EncodeInt(2), IntegerState);

        TransactionContext? escapedChildCtx = null;
        TransactionContext? capturedParentCtx = null;

        TransactionHandle childHandle = h.TxReg.Register(
            h.OwnerB,
            new NamespaceId("ns"),
            new SymbolName("child"),
            (ctx, x) =>
            {
                escapedChildCtx = ctx;
                // 暂停的父帧上下文在子帧期间不得被访问，即使捕获也应投毒。
                Assert.Throws<InvalidOperationException>(() => _ = capturedParentCtx!.Owner);
                return EncodeInt(x.AsInt() + 1);
            },
            TransactionPermissions.InternalInvokable,
            RequiredInt);
        h.TxReg.Export(childHandle, new CapabilityExposure(ExportVisibility.RuntimeOwners));

        CommitRoot root0 = CreateInitialRoot(h.Scope, h.StateReg, h.TxReg);

        // 1. 非所有者写入 + 未授权读取（即使全部被 catch）必须投毒。
        var s1 = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16);
        s1.ExecuteInFrame(h.OwnerA, ctx =>
        {
            ctx.Write(keyA, EncodeInt(100));
            Assert.Throws<UnauthorizedAccessException>(() => ctx.Write(secretB, EncodeInt(999)));
        });
        Assert.True(s1.IsPoisoned);
        Assert.Same(root0, s1.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, false).NewRoot);

        var s1Read = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16);
        s1Read.ExecuteInFrame(h.OwnerA, ctx =>
        {
            ctx.Write(keyA, EncodeInt(100));
            Assert.Throws<UnauthorizedAccessException>(() => _ = ctx.Read(secretB).AsInt());
        });
        Assert.True(s1Read.IsPoisoned);
        Assert.Same(root0, s1Read.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, false).NewRoot);

        // 2. 暂停父帧与已退出子帧逃逸访问（均被 catch）必须投毒。
        var s2 = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16);
        s2.ExecuteInFrame(h.OwnerA, ctx =>
        {
            capturedParentCtx = ctx;
            ctx.Write(keyA, EncodeInt(200));
            _ = ctx.Invoke(childHandle, EncodeInt(1));
            Assert.Throws<InvalidOperationException>(() => _ = escapedChildCtx!.Owner);
        });
        Assert.True(s2.IsPoisoned);
        Assert.Same(root0, s2.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, false).NewRoot);

        // 3. 跨线程访问活跃上下文（使用 ManualResetEventSlim 同步，零 Sleep，且内部捕获异常）必须投毒。
        var s3 = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16);
        s3.ExecuteInFrame(h.OwnerA, ctx =>
        {
            ctx.Write(keyA, EncodeInt(300));
            Exception? backgroundError = null;
            using var done = new ManualResetEventSlim(false);
            _ = Task.Run(() =>
            {
                try
                {
                    _ = ctx.Read(keyA).AsInt();
                }
                catch (Exception ex)
                {
                    backgroundError = ex;
                }
                finally
                {
                    done.Set();
                }
            });
            done.Wait();
            Assert.IsType<InvalidOperationException>(backgroundError);
        });
        Assert.True(s3.IsPoisoned);
        SessionFinalizeResult s3Result = s3.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, false);
        Assert.Equal(TransactionOutcome.Faulted, s3Result.Outcome);
        Assert.Same(root0, s3Result.NewRoot);

        // 4. 会话已终结后，任何持有旧上下文的访问继续抛出 InvalidOperationException。
        Assert.Throws<InvalidOperationException>(() => _ = capturedParentCtx!.Now);
    }

    /// <summary>
    /// F04：验证可变初始值、写入值、Invoke 入参/返回值及快照读取经测试协议编码后完全双向隔离。
    /// </summary>
    [Fact]
    public void F04_MutableStateArgReturnAndSnapshot_ShouldBeIsolatedByEncodedValues()
    {
        var h = CreateHarness("f04.runtime");
        var codec = new FaultyCodec();
        EncodedValue Encode(MutableRecord value) => EncodedValue.CopyFrom(codec.Encode(value));
        MutableRecord Decode(EncodedValue value) => codec.Decode(value.ToArray());
        bool ValidateRecord(EncodedValue value) => Decode(value).Count >= 0;

        var initial = new MutableRecord { Count = 1, Tags = ["init"] };
        StateHandle stateKey = h.StateReg.Register(h.OwnerA, new SymbolName("rec"), Encode(initial), new(ValidateRecord));
        initial.Count = 999;
        initial.Tags.Add("mutated-after-register");

        TransactionHandle echoHandle = h.TxReg.Register(
            h.OwnerB,
            new NamespaceId("ns"),
            new SymbolName("echo_mut"),
            (ctx, bytes) =>
            {
                var arg = Decode(bytes);
                arg.Tags.Add("callee-mutated-arg");
                var ret = new MutableRecord { Count = arg.Count + 10, Tags = [.. arg.Tags] };
                return Encode(ret);
            },
            TransactionPermissions.InternalInvokable,
            new(RejectionPolicy.MustSucceed, ValidateRecord, ValidateRecord));
        h.TxReg.Export(echoHandle, new CapabilityExposure(ExportVisibility.RuntimeOwners));

        CommitRoot root0 = CreateInitialRoot(h.Scope, h.StateReg, h.TxReg);
        Assert.Equal(1, Decode(root0.CreateSnapshot().Read(stateKey)).Count);
        Assert.Equal(["init"], Decode(root0.CreateSnapshot().Read(stateKey)).Tags);

        var session = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16);
        MutableRecord callerArg = new() { Count = 5, Tags = ["arg"] };
        MutableRecord? returnedToCaller = null;

        session.ExecuteInFrame(h.OwnerA, ctx =>
        {
            returnedToCaller = Decode(ctx.Invoke(echoHandle, Encode(callerArg)).RequiredResult());
            // 被调用方修改自己的 arg 副本不得反向污染调用方的 callerArg。
            Assert.Equal(["arg"], callerArg.Tags);

            // 调用方修改返回对象后，再写入状态；后续外部修改也不得污染状态根。
            returnedToCaller.Tags.Add("caller-mutated");
            ctx.Write(stateKey, Encode(returnedToCaller));
            returnedToCaller.Count = -500;
            returnedToCaller.Tags.Clear();
        });

        SessionFinalizeResult res = session.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, true);
        Assert.Equal(TransactionOutcome.Committed, res.Outcome);

        StateSnapshot snap1 = res.NewRoot.CreateSnapshot();
        MutableRecord read1 = Decode(snap1.Read(stateKey));
        Assert.Equal(15, read1.Count);
        Assert.Equal(["arg", "callee-mutated-arg", "caller-mutated"], read1.Tags);

        read1.Tags.Add("snapshot-consumer-tamper");
        MutableRecord read2 = Decode(snap1.Read(stateKey));
        Assert.Equal(["arg", "callee-mutated-arg", "caller-mutated"], read2.Tags);
    }

    /// <summary>
    /// F05：验证被调用方发生状态写入与工作安排后，返回值编码或解码抛出异常且被调用方吞掉异常时，
    /// 整个顶层事务（含状态写入、工作安排与排序序号）必须完全回滚。
    /// </summary>
    [Fact]
    public void F05_CalleeMutatesAndSchedules_ResultCodecThrowsCaughtByCaller_ShouldRollbackAll()
    {
        var h = CreateHarness("f05.runtime");
        StateHandle keyA = h.StateReg.Register(h.OwnerA, new SymbolName("a"), EncodeInt(1), IntegerState);
        StateHandle keyB = h.StateReg.Register(h.OwnerB, new SymbolName("b"), EncodeInt(2), IntegerState);
        var resultCodec = new FaultyCodec();

        TransactionHandle scheduledTarget = h.TxReg.Register(
            h.OwnerB,
            new NamespaceId("ns"),
            new SymbolName("future"),
            (_, _) => EncodeInt(0),
            TransactionPermissions.Schedulable,
            RequiredInt);

        TransactionHandle faultyCallee = h.TxReg.Register(
            h.OwnerB,
            new NamespaceId("ns"),
            new SymbolName("faulty_callee"),
            (ctx, delta) =>
            {
                ctx.Write(keyB, EncodeInt(ctx.Read(keyB).AsInt() + delta.AsInt()));
                _ = ctx.Schedule(scheduledTarget, EncodeInt(1), ctx.Now + TimeSpan.FromSeconds(5));
                return EncodedValue.CopyFrom(resultCodec.Encode(new MutableRecord { Count = 42, Tags = ["ok"] }));
            },
            TransactionPermissions.InternalInvokable,
            new(RejectionPolicy.MustSucceed, FourBytes, bytes => resultCodec.Decode(bytes.ToArray()).Count == 42));
        h.TxReg.Export(faultyCallee, new CapabilityExposure(ExportVisibility.RuntimeOwners));

        CommitRoot root0 = CreateInitialRoot(h.Scope, h.StateReg, h.TxReg);

        // 1. 测试 Encode 阶段抛异常被调用方 catch。
        resultCodec.ThrowOnEncode = true;
        resultCodec.ThrowOnDecode = false;
        var sessionEncodeFail = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16);
        sessionEncodeFail.ExecuteInFrame(h.OwnerA, ctx =>
        {
            ctx.Write(keyA, EncodeInt(100));
            Assert.Throws<InvalidOperationException>(() => _ = ctx.Invoke(faultyCallee, EncodeInt(10)));
            ctx.Write(keyA, EncodeInt(101));
        });
        SessionFinalizeResult encodeFailResult = sessionEncodeFail.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, true);
        Assert.Equal(TransactionOutcome.Faulted, encodeFailResult.Outcome);
        Assert.Same(root0, encodeFailResult.NewRoot);
        Assert.Equal(0, encodeFailResult.NewRoot.PendingWork.Count);
        Assert.Equal(0L, encodeFailResult.NewRoot.OrderSequence);

        // 2. 测试 Decode 阶段（出帧返回给调用方前）抛异常被调用方 catch。
        resultCodec.ThrowOnEncode = false;
        resultCodec.ThrowOnDecode = true;
        var sessionDecodeFail = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16);
        sessionDecodeFail.ExecuteInFrame(h.OwnerA, ctx =>
        {
            ctx.Write(keyA, EncodeInt(200));
            Assert.Throws<InvalidOperationException>(() => _ = ctx.Invoke(faultyCallee, EncodeInt(20)));
        });
        SessionFinalizeResult decodeFailResult = sessionDecodeFail.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, true);
        Assert.Equal(TransactionOutcome.Faulted, decodeFailResult.Outcome);
        Assert.Same(root0, decodeFailResult.NewRoot);
        Assert.Equal(1, decodeFailResult.NewRoot.CreateSnapshot().Read(keyA).AsInt());
        Assert.Equal(2, decodeFailResult.NewRoot.CreateSnapshot().Read(keyB).AsInt());
        Assert.Equal(0, decodeFailResult.NewRoot.PendingWork.Count);
    }

    /// <summary>
    /// F06：验证纯最终约束失败时，草稿中的状态写入、工作安排以及对已有待处理工作的取消操作全部完整回滚。
    /// </summary>
    [Fact]
    public void F06_FinalConstraintFailure_ShouldRollbackWritesSchedulesAndCancels()
    {
        var h = CreateHarness("f06.runtime");
        StateHandle balanceKey = h.StateReg.Register(h.OwnerA, new SymbolName("balance"), EncodeInt(100), IntegerState);

        TransactionHandle futureHandle = h.TxReg.Register(
            h.OwnerA,
            new NamespaceId("ns"),
            new SymbolName("future"),
            (_, _) => EncodeInt(0),
            TransactionPermissions.Schedulable,
            RequiredInt);

        StateStore store0 = h.StateReg.FreezeAndCreateInitialStore();
        h.TxReg.Freeze();

        WorkId existingWorkId = h.Issuer.AllocateWorkId();
        PendingWorkIndex initialPending = PendingWorkIndex.Empty(h.Scope).Add(new PendingWorkEntry(
            existingWorkId,
            futureHandle,
            EncodeInt(1),
            new WorkOrderKey(new LogicalInstant(500), 1),
            new WorkIssuer(WorkIssuerKind.External, default),
            RejectionPolicy.MustSucceed,
            null));

        var root0 = new CommitRoot(
            h.Scope,
            new LogicalInstant(100),
            Revision.Zero,
            store0,
            initialPending,
            orderSequence: 1,
            sameInstantWorkCount: 0,
            lastCommitRecord: null);

        FinalConstraintEntry[] constraints =
        [
            new FinalConstraintEntry("NonNegativeBalance", view =>
            {
                if (view.Current.Read(balanceKey).AsInt() < 0)
                {
                    throw new InvalidOperationException("Balance cannot be negative.");
                }
            })
        ];

        var session = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, constraints, 64, 16);
        WorkId? stagedScheduleId = null;

        session.ExecuteInFrame(h.OwnerA, ctx =>
        {
            ctx.Write(balanceKey, EncodeInt(-50));
            Assert.True(ctx.Cancel(existingWorkId));
            stagedScheduleId = ctx.Schedule(futureHandle, EncodeInt(2), ctx.Now + TimeSpan.FromSeconds(1));
        });

        SessionFinalizeResult result = session.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, true);
        Assert.Equal(TransactionOutcome.Faulted, result.Outcome);
        Assert.Same(root0, result.NewRoot);
        Assert.Equal(100, result.NewRoot.CreateSnapshot().Read(balanceKey).AsInt());
        Assert.Equal(1, result.NewRoot.PendingWork.Count);
        Assert.True(result.NewRoot.PendingWork.TryGet(existingWorkId, out _));
        Assert.False(result.NewRoot.PendingWork.TryGet(stagedScheduleId!.Value, out _));
        Assert.Equal(1L, result.NewRoot.OrderSequence);
    }

    /// <summary>
    /// F07：验证事务内部允许短暂无效中间状态，通过同步 <c>Invoke</c> 联合修复后在最终提交时满足整根约束。
    /// </summary>
    [Fact]
    public void F07_TemporaryInvalidIntermediateStateRepairedViaInvoke_ShouldPassConstraintAndCommit()
    {
        var h = CreateHarness("f07.runtime");
        StateHandle keyA = h.StateReg.Register(h.OwnerA, new SymbolName("part_a"), EncodeInt(50), IntegerState);
        StateHandle keyB = h.StateReg.Register(h.OwnerB, new SymbolName("part_b"), EncodeInt(50), IntegerState);

        TransactionHandle repairB = h.TxReg.Register(
            h.OwnerB,
            new NamespaceId("ns"),
            new SymbolName("repair_b"),
            (ctx, targetB) =>
            {
                ctx.Write(keyB, targetB);
                return EncodeInt(0);
            },
            TransactionPermissions.InternalInvokable,
            RequiredInt);
        h.TxReg.Export(repairB, new CapabilityExposure(ExportVisibility.RuntimeOwners));

        CommitRoot root0 = CreateInitialRoot(h.Scope, h.StateReg, h.TxReg);
        FinalConstraintEntry[] constraints =
        [
            new FinalConstraintEntry("SumEquals100", view =>
            {
                int sum = view.Current.Read(keyA).AsInt() + view.Current.Read(keyB).AsInt();
                if (sum != 100)
                {
                    throw new InvalidOperationException($"Conservation violated: {sum} != 100");
                }

                Assert.True(view.HasWritten(keyA));
                Assert.True(view.HasWritten(keyB));
                Assert.Equal(2, view.WrittenKeys.Count);
                Assert.Equal(100, view.Before.Read(keyA).AsInt() + view.Before.Read(keyB).AsInt());
            })
        ];

        var session = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, constraints, 64, 16);
        session.ExecuteInFrame(h.OwnerA, ctx =>
        {
            // 此刻 part_a + part_b == 40 + 50 == 90（暂态不守恒），随后通过 Invoke 修复 part_b 为 60。
            ctx.Write(keyA, EncodeInt(40));
            _ = ctx.Invoke(repairB, EncodeInt(60));
        });

        SessionFinalizeResult result = session.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, true);
        Assert.Equal(TransactionOutcome.Committed, result.Outcome);
        Assert.Equal(40, result.NewRoot.CreateSnapshot().Read(keyA).AsInt());
        Assert.Equal(60, result.NewRoot.CreateSnapshot().Read(keyB).AsInt());
    }

    /// <summary>
    /// F08：验证已回滚事务中签发的 <see cref="WorkId"/> 永不复用，且在后续事务中传入 <c>Cancel</c>
    /// 干净返回 <see langword="false"/>（不抛异常、不投毒、不误删后续正常安排的新工作）。
    /// </summary>
    [Fact]
    public void F08_WorkIdFromRolledBackTransaction_ShouldNeverReuseAndCancelReturnsFalseCleanly()
    {
        var h = CreateHarness("f08.runtime");
        TransactionHandle workHandle = h.TxReg.Register(
            h.OwnerA,
            new NamespaceId("ns"),
            new SymbolName("task"),
            (_, _) => EncodeInt(0),
            TransactionPermissions.Schedulable,
            RequiredInt);

        CommitRoot root0 = CreateInitialRoot(h.Scope, h.StateReg, h.TxReg);

        // 1. 会话 1 安排工作后触发最终约束失败回滚，记住已发行但未生效的 rolledBackWorkId。
        WorkId rolledBackWorkId = default;
        FinalConstraintEntry[] failConstraint = [new FinalConstraintEntry("AlwaysFail", _ => throw new InvalidOperationException("Boom"))];
        var s1 = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, failConstraint, 64, 16);
        s1.ExecuteInFrame(h.OwnerA, ctx =>
        {
            rolledBackWorkId = ctx.Schedule(workHandle, EncodeInt(1), ctx.Now + TimeSpan.FromSeconds(1));
        });
        Assert.Equal(TransactionOutcome.Faulted, s1.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, false).Outcome);

        // 2. 会话 2 正常安排并提交新工作 liveWorkId，其 IssuanceSerial 必须严格递增且不同于 rolledBackWorkId。
        WorkId liveWorkId = default;
        var s2 = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, [], 64, 16);
        s2.ExecuteInFrame(h.OwnerA, ctx =>
        {
            liveWorkId = ctx.Schedule(workHandle, EncodeInt(2), ctx.Now + TimeSpan.FromSeconds(1));
        });
        SessionFinalizeResult s2Res = s2.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, true);
        Assert.Equal(TransactionOutcome.Committed, s2Res.Outcome);
        Assert.NotEqual(rolledBackWorkId, liveWorkId);
        Assert.True(liveWorkId.IssuanceSerial > rolledBackWorkId.IssuanceSerial);

        // 3. 会话 3 调用 Cancel(rolledBackWorkId) 必须干净返回 false，且不投毒并保留 liveWorkId。
        var s3 = new TransactionSession(s2Res.NewRoot, s2Res.NewRoot.Now, h.Issuer, h.TxReg, [], 64, 16);
        bool cancelResult = true;
        s3.ExecuteInFrame(h.OwnerA, ctx =>
        {
            cancelResult = ctx.Cancel(rolledBackWorkId);
        });
        Assert.False(cancelResult);
        Assert.False(s3.IsPoisoned);

        SessionFinalizeResult s3Res = s3.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, false);
        Assert.Equal(TransactionOutcome.Committed, s3Res.Outcome);
        Assert.Equal(1, s3Res.NewRoot.PendingWork.Count);
        Assert.True(s3Res.NewRoot.PendingWork.TryGet(liveWorkId, out _));
    }

    /// <summary>
    /// F23：验证 <see cref="Revision"/>、同刻工作计数、<see cref="WorkOrderKey.OrderSequence"/>、
    /// <see cref="WorkId"/> 发行序号以及最大待处理数/最大调用深度在到达上限时均干净故障且零回绕。
    /// </summary>
    [Fact]
    public void F23_NumericAndBudgetOverflows_ShouldFailCleanlyWithoutWraparound()
    {
        var h = CreateHarness("f23.runtime");
        StateHandle counterKey = h.StateReg.Register(h.OwnerA, new SymbolName("c"), EncodeInt(0), IntegerState);
        TransactionHandle schedHandle = h.TxReg.Register(
            h.OwnerA,
            new NamespaceId("ns"),
            new SymbolName("s"),
            (_, _) => EncodeInt(0),
            TransactionPermissions.Schedulable,
            RequiredInt);

        TransactionHandle recursiveHandle = default;
        recursiveHandle = h.TxReg.Register(
            h.OwnerA,
            new NamespaceId("ns"),
            new SymbolName("rec"),
            (ctx, depth) => depth.AsInt() <= 0 ? EncodeInt(0) :
                EncodeInt(ctx.Invoke(recursiveHandle, EncodeInt(depth.AsInt() - 1)).RequiredResult().AsInt() + 1),
            TransactionPermissions.InternalInvokable,
            RequiredInt);

        StateStore store0 = h.StateReg.FreezeAndCreateInitialStore();
        h.TxReg.Freeze();

        // 1. Revision == long.MaxValue 时提交（正常提交与可消费拒绝结算）均报告 Faulted 而不回绕。
        var maxRevRoot = new CommitRoot(
            h.Scope,
            new LogicalInstant(100),
            new Revision(long.MaxValue),
            store0,
            PendingWorkIndex.Empty(h.Scope),
            0,
            0,
            null);
        var sRev = new TransactionSession(maxRevRoot, maxRevRoot.Now, h.Issuer, h.TxReg, [], 64, 16);
        sRev.ExecuteInFrame(h.OwnerA, ctx => ctx.Write(counterKey, EncodeInt(1)));
        SessionFinalizeResult revRes = sRev.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, false);
        Assert.Equal(TransactionOutcome.Faulted, revRes.Outcome);
        Assert.Equal(long.MaxValue, revRes.NewRoot.Revision.Value);

        // 2. SameInstantWorkCount == long.MaxValue 且要求递增时，在正常提交与可消费拒绝结算均 Faulted。
        WorkId consumableWork = h.Issuer.AllocateWorkId();
        var pendingWithOne = PendingWorkIndex.Empty(h.Scope).Add(new PendingWorkEntry(
            consumableWork,
            schedHandle,
            EncodeInt(1),
            new WorkOrderKey(new LogicalInstant(100), 1),
            new WorkIssuer(WorkIssuerKind.External, default),
            RejectionPolicy.Consumable,
            null));
        var maxSameInstantRoot = new CommitRoot(
            h.Scope,
            new LogicalInstant(100),
            new Revision(1),
            store0,
            pendingWithOne,
            1,
            long.MaxValue,
            null);

        var sSame = new TransactionSession(maxSameInstantRoot, maxSameInstantRoot.Now, h.Issuer, h.TxReg, [], 64, 16);
        sSame.ExecuteInFrame(h.OwnerA, ctx => ctx.Write(counterKey, EncodeInt(1)));
        Assert.Equal(TransactionOutcome.Faulted, sSame.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, incrementSameInstantWorkCount: true).Outcome);

        var sSameReject = new TransactionSession(maxSameInstantRoot, maxSameInstantRoot.Now, h.Issuer, h.TxReg, [], 64, 16, currentWorkId: consumableWork);
        Assert.Throws<TransactionRejectedException>(() => sSameReject.ExecuteInFrame(h.OwnerA, ctx => ctx.Reject("CODE", "msg")));
        Assert.Equal(TransactionOutcome.Faulted, sSameReject.FinalizeRoot(CommitSource.ScheduledWork, consumableWork, schedHandle, RejectionPolicy.Consumable, incrementSameInstantWorkCount: true).Outcome);

        // 3. OrderSequence == long.MaxValue 与 WorkId serial == long.MaxValue 时 Schedule 投毒并抛出 OverflowException。
        var maxSeqRoot = new CommitRoot(
            h.Scope,
            new LogicalInstant(100),
            Revision.Zero,
            store0,
            PendingWorkIndex.Empty(h.Scope),
            orderSequence: long.MaxValue,
            sameInstantWorkCount: 0,
            null);
        var sSeq = new TransactionSession(maxSeqRoot, maxSeqRoot.Now, h.Issuer, h.TxReg, [], 64, 16);
        sSeq.ExecuteInFrame(h.OwnerA, ctx => Assert.Throws<OverflowException>(() => ctx.Schedule(schedHandle, EncodeInt(1), ctx.Now)));
        Assert.True(sSeq.IsPoisoned);

        var maxSerialIssuer = new TestWorkIssuer(h.Scope, long.MaxValue);
        var normalRoot = new CommitRoot(h.Scope, new LogicalInstant(100), Revision.Zero, store0, PendingWorkIndex.Empty(h.Scope), 0, 0, null);
        var sSerial = new TransactionSession(normalRoot, normalRoot.Now, maxSerialIssuer, h.TxReg, [], 64, 16);
        sSerial.ExecuteInFrame(h.OwnerA, ctx => Assert.Throws<OverflowException>(() => ctx.Schedule(schedHandle, EncodeInt(1), ctx.Now)));
        Assert.True(sSerial.IsPoisoned);

        // 4. MaxPendingWork 与 MaxInvokeDepth 越界保护。
        var sBudget = new TransactionSession(normalRoot, normalRoot.Now, h.Issuer, h.TxReg, [], maxPendingWork: 1, maxInvokeDepth: 2);
        sBudget.ExecuteInFrame(h.OwnerA, ctx =>
        {
            _ = ctx.Schedule(schedHandle, EncodeInt(1), ctx.Now);
            Assert.Throws<InvalidOperationException>(() => ctx.Schedule(schedHandle, EncodeInt(2), ctx.Now));
        });
        Assert.True(sBudget.IsPoisoned);

        var sDepth = new TransactionSession(normalRoot, normalRoot.Now, h.Issuer, h.TxReg, [], maxPendingWork: 10, maxInvokeDepth: 2);
        sDepth.ExecuteInFrame(h.OwnerA, ctx => Assert.Throws<InvalidOperationException>(() => ctx.Invoke(recursiveHandle, EncodeInt(2))));
        Assert.True(sDepth.IsPoisoned);
    }

    /// <summary>
    /// F24：验证 <see cref="IReadOnlyStateView"/> 与 <see cref="TransactionValidationView"/> 不提供任何写/调度/调用方法，
    /// 且约束内部视图违例（如逃逸后读取、或吞掉非法键异常）均导致当前顶层事务 Faulted。
    /// </summary>
    [Fact]
    public void F24_ValidationView_ShouldBeStrictlyReadOnlyAndPoisonOnViolationOrEscape()
    {
        // 1. 反射核查 IReadOnlyStateView 与 TransactionValidationView 没有任何 Write/Schedule/Invoke/Cancel 方法。
        MethodInfo[] viewMethods = typeof(IReadOnlyStateView)
            .GetMethods()
            .Concat(typeof(TransactionValidationView).GetMethods())
            .ToArray();
        string[] forbiddenNames = ["Write", "Schedule", "Invoke", "Cancel", "Reject"];
        foreach (MethodInfo method in viewMethods)
        {
            Assert.DoesNotContain(method.Name, forbiddenNames);
        }

        var h = CreateHarness("f24.runtime");
        var foreignH = CreateHarness("f24.foreign");
        StateHandle keyA = h.StateReg.Register(h.OwnerA, new SymbolName("a"), EncodeInt(10), IntegerState);
        StateHandle foreignKey = foreignH.StateReg.Register(foreignH.OwnerA, new SymbolName("f"), EncodeInt(99), IntegerState);
        _ = CreateInitialRoot(foreignH.Scope, foreignH.StateReg, foreignH.TxReg);

        CommitRoot root0 = CreateInitialRoot(h.Scope, h.StateReg, h.TxReg);

        // 2. 约束内尝试对跨实例键调用 HasWritten 且在约束内 catch 异常，仍必须投毒导致 Faulted。
        FinalConstraintEntry[] catchForeignInConstraint =
        [
            new FinalConstraintEntry("CatchForeignKey", view =>
            {
                Assert.Throws<ArgumentException>(() => view.HasWritten(foreignKey));
            })
        ];
        var s1 = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, catchForeignInConstraint, 64, 16);
        s1.ExecuteInFrame(h.OwnerA, ctx => ctx.Write(keyA, EncodeInt(20)));
        SessionFinalizeResult res1 = s1.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, true);
        Assert.Equal(TransactionOutcome.Faulted, res1.Outcome);
        Assert.Same(root0, res1.NewRoot);

        // 3. 约束将 view.Current 泄漏到事务外，后续读取必须立即抛出 InvalidOperationException。
        IReadOnlyStateView? escapedView = null;
        FinalConstraintEntry[] escapeViewConstraint =
        [
            new FinalConstraintEntry("EscapeView", view =>
            {
                escapedView = view.Current;
            })
        ];
        var s2 = new TransactionSession(root0, root0.Now, h.Issuer, h.TxReg, escapeViewConstraint, 64, 16);
        s2.ExecuteInFrame(h.OwnerA, ctx => ctx.Write(keyA, EncodeInt(30)));
        SessionFinalizeResult res2 = s2.FinalizeRoot(CommitSource.Execute, null, null, RejectionPolicy.MustSucceed, true);
        Assert.Equal(TransactionOutcome.Committed, res2.Outcome);
        Assert.NotNull(escapedView);
        Assert.Throws<InvalidOperationException>(() => _ = escapedView!.Read(keyA).AsInt());
    }
}
