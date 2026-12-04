// ============================================================================
// 模块分层：Test - Layer 1 多尺度调度与量化负载验收测试（Avls.Kernel.Tests.Scenarios）
// 文件职责：验证 G06/R05 多尺度选择性边界调度（1s/1m/1h 共存 1 小时及可交换/耦合演化器）、
//           §4.3.1 R07 值隔离双路径量化负载对比、§7.6 R08 高密度并发待处理规模验证、
//           R09 连续推进下零饥饿并发接纳量化延迟，以及 §10.1 7 逻辑天与 10,000 工作项长时稳定性。
// ============================================================================

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Avls.Kernel.Messaging;
using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.Scheduling;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;
using Xunit.Abstractions;

namespace Avls.Kernel.Tests.Scenarios;

/// <summary>
/// 针对 G06 多尺度边界调度、R07 值隔离负载、R08 待处理工作规模、R09 公平接纳与长时稳定性的量化验收测试。
/// </summary>
public sealed class MultiScaleAndLoadVerificationTests
{
    private readonly ITestOutputHelper _output;

    /// <summary>
    /// 使用 xUnit 测试输出通道初始化测试类，以记录真实测得的耗时与内存分配指标。
    /// </summary>
    /// <param name="output">xUnit 日志输出助手。</param>
    public MultiScaleAndLoadVerificationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    /// <summary>
    /// 用于 R07 值隔离负载对比的嵌套可变聚合类型（经 <see cref="JsonValueCodec{T}"/> 隔离）。
    /// </summary>
    public sealed class NestedMutableAggregate
    {
        /// <summary>获取或设置主版本号计数器。</summary>
        public int Version { get; set; }

        /// <summary>获取或设置聚合标签。</summary>
        public string Label { get; set; } = string.Empty;

        /// <summary>获取或设置嵌套指标字典。</summary>
        public Dictionary<string, int> Metrics { get; set; } = new(StringComparer.Ordinal);

        /// <summary>获取或设置嵌套审计标签列表。</summary>
        public List<string> Tags { get; set; } = [];
    }

    /// <summary>
    /// 用于 R08 规模验证的工作项命令载荷。
    /// </summary>
    /// <param name="Tag">工作项唯一测试编号。</param>
    /// <param name="IsFollowUp">指示该项是否为同刻派生微步后续工作。</param>
    public readonly record struct ScaleWorkPayload(int Tag, bool IsFollowUp);

    /// <summary>
    /// 用于长时 10,000 工作项稳定性测试的命令载荷。
    /// </summary>
    /// <param name="SpawnFollowUp">是否派生 1 条同刻后续工作。</param>
    /// <param name="RunRejectedCandidate">是否先执行 1 次必被拒绝的试探候选。</param>
    public readonly record struct MixedWorkPayload(bool SpawnFollowUp, bool RunRejectedCandidate);

    /// <summary>
    /// 验证 G06 / R05 多尺度选择性边界调度：高频（1 秒）、中频（1 分钟）、低频（1 小时）采样网格
    /// 与连续权威区间演化（<c>accumulator += 2 * seconds</c>）共存推进完整 1 逻辑小时（3600 秒）；
    /// 对比单次推进、均匀/整秒分段推进以及含半秒纯截断边界的分段推进，
    /// 确认连续状态与离散计数完全一致，且未匹配协调器被路由真正跳过（低频仅调用 1 次而非 3600 次）。
    /// </summary>
    [Fact]
    public void MultiScaleSelectiveBoundary_OneFullLogicalHour_SkipsUnmatchedCoordinators()
    {
        var single = RunOneHourMultiScale([TimeSpan.FromSeconds(3600)]);
        var regular = RunOneHourMultiScale([
            TimeSpan.FromSeconds(600),
            TimeSpan.FromSeconds(1800),
            TimeSpan.FromSeconds(2700),
            TimeSpan.FromSeconds(3600),
        ]);
        var oddWholeSeconds = RunOneHourMultiScale([
            TimeSpan.FromSeconds(123),
            TimeSpan.FromSeconds(2345),
            TimeSpan.FromSeconds(3600),
        ]);
        var subSecondTruncations = RunOneHourMultiScale([
            TimeSpan.FromMilliseconds(123_500),
            TimeSpan.FromMilliseconds(2_345_500),
            TimeSpan.FromSeconds(3600),
        ]);

        foreach (var run in new[] { single, regular, oddWholeSeconds, subSecondTruncations })
        {
            Assert.Equal(7200L, run.Accumulator);
            Assert.Equal(3600, run.HighCount);
            Assert.Equal(60, run.MediumCount);
            Assert.Equal(1, run.LowCount);
            Assert.Equal(3600, run.HighCallbackInvocations);
            Assert.Equal(60, run.MediumCallbackInvocations);
            Assert.Equal(1, run.LowCallbackInvocations);
            Assert.Equal(3661L, run.Diagnostics.TotalCoordinatorDispatches);
            Assert.Equal(3600L, run.Diagnostics.SourceTriggerCounts[run.HighSource]);
            Assert.Equal(60L, run.Diagnostics.SourceTriggerCounts[run.MediumSource]);
            Assert.Equal(1L, run.Diagnostics.SourceTriggerCounts[run.LowSource]);
        }

        // 整秒切分共 3600 个边界：3600 * 3 - 3661 = 7139 次精准跳过。
        Assert.Equal(3600L, single.Diagnostics.TotalBoundariesExecuted);
        Assert.Equal(7139L, single.Diagnostics.TotalCoordinatorSkipped);
        Assert.Equal(7139L, regular.Diagnostics.TotalCoordinatorSkipped);
        Assert.Equal(7139L, oddWholeSeconds.Diagnostics.TotalCoordinatorSkipped);

        // 2 个半秒纯截断边界（123.5s 与 2345.5s）：共 3602 个边界，额外跳过 2 * 3 = 6 次（总计 7145 次）。
        Assert.Equal(3602L, subSecondTruncations.Diagnostics.TotalBoundariesExecuted);
        Assert.Equal(7145L, subSecondTruncations.Diagnostics.TotalCoordinatorSkipped);

        _output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"[G06 1h MultiScale] single={single.ElapsedMs:F2}ms, regular={regular.ElapsedMs:F2}ms, odd={oddWholeSeconds.ElapsedMs:F2}ms, subsec={subSecondTruncations.ElapsedMs:F2}ms | dispatches={single.Diagnostics.TotalCoordinatorDispatches}, skipped={single.Diagnostics.TotalCoordinatorSkipped} (subsec skipped={subSecondTruncations.Diagnostics.TotalCoordinatorSkipped})"));
    }

    /// <summary>
    /// 验证独立可交换区间演化器（调换 <c>order</c> 与注册顺序结果完全一致）与
    /// 耦合非交换联合演化器（通过同步参与者操作传递更新并产生确定性轨迹）。
    /// </summary>
    [Fact]
    public void IntervalEvolvers_CommutativeIndependentVsCoupledJoint_BehaveDeterministically()
    {
        var forwardSingle = RunCommutativePair(reverseOrder: false, [TimeSpan.FromMinutes(10)]);
        var reversedSingle = RunCommutativePair(reverseOrder: true, [TimeSpan.FromMinutes(10)]);
        var forwardSegmented = RunCommutativePair(reverseOrder: false, [TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(10)]);
        var reversedSegmented = RunCommutativePair(reverseOrder: true, [TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(7), TimeSpan.FromMinutes(10)]);

        // A: 10 + 3*10 = 40; B: 20 + 5*10 = 70（严格基于 ReadBefore，顺序与分段均无关）
        Assert.Equal((40, 70), forwardSingle);
        Assert.Equal(forwardSingle, reversedSingle);
        Assert.Equal(forwardSingle, forwardSegmented);
        Assert.Equal(forwardSingle, reversedSegmented);

        // 耦合非交换联合演化：Primary 先写 +10*minutes，再同步调用 Secondary 将新 Primary 值累加进 Secondary。
        var coupledSingleA = RunCoupledJoint([TimeSpan.FromMinutes(3)]);
        var coupledSingleB = RunCoupledJoint([TimeSpan.FromMinutes(3)]);
        Assert.Equal((30, 30), coupledSingleA);
        Assert.Equal(coupledSingleA, coupledSingleB);

        // 分两步 [0,1) -> (10, 10)，[1,3) -> (30, 10+30=40)，确定性反映耦合步长语义。
        var coupledTwoStep = RunCoupledJoint([TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(3)]);
        Assert.Equal((30, 40), coupledTwoStep);
    }

    /// <summary>
    /// 验证 §4.3.1 R07 值隔离双路径量化负载对比：
    /// 在预热后分别实测 <c>1,000</c> 与 <c>10,000</c> 次读取、单元素更新、被拒候选与历史快照保留，
    /// 涵盖 Direct 标量、JsonValueCodec 嵌套可变聚合、Direct <see cref="ImmutableArray{T}"/>(256)、
    /// JsonValueCodec <see cref="List{T}"/>(256) 与二进制 <see cref="DelegateValueCodec{T}"/>(256)；
    /// 同时断言 <c>Before</c>/<c>Current</c>/<c>Committed</c>/<c>Query</c> 全路径严格隔离及 Direct 读取显著低分配。
    /// </summary>
    [Fact]
    public void ValueIsolationLoadComparison_DirectVsJsonVsBinaryCodec_R07()
    {
        const int collectionSize = 256;
        var initialImmutable = Enumerable.Range(0, collectionSize).ToImmutableArray();
        var initialList = Enumerable.Range(0, collectionSize).ToList();
        var nestedCodec = new JsonValueCodec<NestedMutableAggregate>();
        var listJsonCodec = new JsonValueCodec<List<int>>();
        var listBinaryCodec = CreateBinaryIntListCodec();

        var options = new RuntimeOptions
        {
            MaxCandidateAttemptsPerTransaction = 50_000,
            MaxWorkItemsPerAdvance = 50_000,
            MaxWorkItemsPerInstant = 50_000,
            CommitHistoryCapacity = 64,
        };

        var builder = new RuntimeBuilder(options);
        var ns = new NamespaceId("bench.r07");
        var p = builder.RegisterParticipant(ns, new SymbolName("worker"));
        var owner = builder.RegisterOwner(ns, new SymbolName("store"), p);

        var scalarKey = builder.RegisterDirectState(owner, new SymbolName("scalar"), 0);
        var nestedKey = builder.RegisterCodecState(
            owner,
            new SymbolName("nested_json"),
            nestedCodec,
            new NestedMutableAggregate
            {
                Version = 0,
                Label = "initial",
                Metrics = new Dictionary<string, int>(StringComparer.Ordinal) { ["cpu"] = 10, ["mem"] = 20 },
                Tags = ["alpha", "beta"],
            });
        var directArrKey = builder.RegisterDirectState(owner, new SymbolName("array_direct"), initialImmutable);
        var listJsonKey = builder.RegisterCodecState(owner, new SymbolName("list_json"), listJsonCodec, initialList);
        var listBinKey = builder.RegisterCodecState(owner, new SymbolName("list_binary"), listBinaryCodec, initialList);

        var queryNested = builder.RegisterQuery<Unit, NestedMutableAggregate>(
            ns,
            new SymbolName("get_nested"),
            (view, _) => view.Read(nestedKey),
            resultCodec: nestedCodec);

        var verifyIsolationCmd = builder.RegisterCommand<Unit>(
            ns,
            new SymbolName("verify_isolation"),
            p,
            (ctx, _) =>
            {
                // 1. 写入后篡改原输入对象，不得污染 Current。
                var input = new NestedMutableAggregate
                {
                    Version = 42,
                    Label = "written",
                    Metrics = new Dictionary<string, int>(StringComparer.Ordinal) { ["cpu"] = 99 },
                    Tags = ["clean"],
                };
                ctx.Write(nestedKey, input);
                input.Version = -1;
                input.Tags.Add("mutated-after-write");

                // 2. 篡改 Before 返回值，不得污染再次 ReadBefore。
                var before1 = ctx.ReadBefore(nestedKey);
                before1.Tags.Add("mutated-before");
                var before2 = ctx.ReadBefore(nestedKey);
                if (before2.Tags.Contains("mutated-before"))
                {
                    return CommandResult.RejectAndSettle("iso.before", "Before view leaked mutable alias.");
                }

                // 3. 篡改 Current 返回值，不得污染再次 ReadCurrent。
                var cur1 = ctx.ReadCurrent(nestedKey);
                if (cur1.Version != 42 || cur1.Tags.Contains("mutated-after-write"))
                {
                    return CommandResult.RejectAndSettle("iso.write", "Write input alias leaked into Current.");
                }

                cur1.Tags.Add("mutated-current");
                var cur2 = ctx.ReadCurrent(nestedKey);
                if (cur2.Tags.Contains("mutated-current"))
                {
                    return CommandResult.RejectAndSettle("iso.current", "Current view leaked mutable alias.");
                }

                // 4. 篡改 QueryCurrent 返回值，不得污染后续查询或草稿。
                var q1 = ctx.QueryCurrent(queryNested, Unit.Value);
                q1.Tags.Add("mutated-query-current");
                var q2 = ctx.QueryCurrent(queryNested, Unit.Value);
                if (q2.Tags.Contains("mutated-query-current"))
                {
                    return CommandResult.RejectAndSettle("iso.query_current", "QueryCurrent leaked mutable alias.");
                }

                return CommandResult.Accept();
            });

        var batchBenchCmd = builder.RegisterCommand<(int Mode, int Count, bool RejectCandidates)>(
            ns,
            new SymbolName("batch_bench"),
            p,
            (ctx, arg) =>
            {
                if (arg.RejectCandidates)
                {
                    for (var i = 0; i < arg.Count; i++)
                    {
                        var idx = i & 255;
                        ctx.TryCandidate(
                            CandidateValidationMode.Local,
                            c =>
                            {
                                ApplySingleUpdate(c, arg.Mode, idx, i, scalarKey, nestedKey, directArrKey, listJsonKey, listBinKey);
                                return ParticipantResult.Reject("bench.reject", "intentional");
                            });
                    }
                }
                else
                {
                    for (var i = 0; i < arg.Count; i++)
                    {
                        var idx = i & 255;
                        ApplySingleUpdate(ctx, arg.Mode, idx, i, scalarKey, nestedKey, directArrKey, listJsonKey, listBinKey);
                    }
                }

                return CommandResult.Accept();
            },
            payloadCodec: new DelegateValueCodec<(int Mode, int Count, bool RejectCandidates)>(
                v =>
                {
                    var b = new byte[9];
                    BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(0, 4), v.Mode);
                    BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4, 4), v.Count);
                    b[8] = v.RejectCandidates ? (byte)1 : (byte)0;
                    return b;
                },
                b => (
                    BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(0, 4)),
                    BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(4, 4)),
                    b[8] != 0)));

        var singleCommitCmd = builder.RegisterCommand<int>(
            ns,
            new SymbolName("single_commit_update"),
            p,
            (ctx, mode) =>
            {
                var step = ctx.ReadCurrent(scalarKey) + 1;
                ApplySingleUpdate(ctx, mode, step & 255, step, scalarKey, nestedKey, directArrKey, listJsonKey, listBinKey);
                return CommandResult.Accept();
            });

        using var runtime = builder.Build();

        // 验证构造后修改原始 List 不影响初态快照。
        initialList[0] = -999;
        Assert.Equal(0, runtime.GetSnapshot().Read(listJsonKey)[0]);
        Assert.Equal(0, runtime.GetSnapshot().Read(listBinKey)[0]);

        // 验证 Before / Current / Committed / Query 全路径隔离一致。
        var snapBeforeIso = runtime.GetSnapshot();
        Assert.True(runtime.SubmitCommand(verifyIsolationCmd, Unit.Value).IsAdmitted);
        var isoAdv = runtime.AdvanceTo(LogicalInstant.Zero);
        Assert.Equal(AdvanceStatus.Completed, isoAdv.Status);
        Assert.Equal(CommitKind.WorkExecution, Assert.Single(isoAdv.Commits).Kind);

        var snapAfterIso = runtime.GetSnapshot();
        var committedRead = snapAfterIso.Read(nestedKey);
        Assert.Equal(42, committedRead.Version);
        committedRead.Tags.Add("mutated-committed");
        Assert.DoesNotContain("mutated-committed", snapAfterIso.Read(nestedKey).Tags);
        Assert.Equal(0, snapBeforeIso.Read(nestedKey).Version);

        var extQuery = runtime.ExecuteQuery(queryNested, Unit.Value);
        extQuery.Tags.Add("mutated-ext-query");
        Assert.DoesNotContain("mutated-ext-query", runtime.ExecuteQuery(queryNested, Unit.Value).Tags);

        string[] modeNames =
        [
            "Direct<int>",
            "JsonCodec<NestedAggregate>",
            "Direct<ImmutableArray<int>[256]>",
            "JsonCodec<List<int>[256]>",
            "BinaryCodec<List<int>[256]>",
        ];

        // 预热 JIT 与编解码器缓存。
        var warmupSnap = runtime.GetSnapshot();
        for (var mode = 0; mode < modeNames.Length; mode++)
        {
            MeasureReads(warmupSnap, mode, 100, scalarKey, nestedKey, directArrKey, listJsonKey, listBinKey);
            runtime.SubmitCommand(batchBenchCmd, (mode, 50, false));
            runtime.SubmitCommand(batchBenchCmd, (mode, 50, true));
            runtime.AdvanceTo(LogicalInstant.Zero);
        }

        _output.WriteLine("[R07 Value Isolation Load Comparison]");
        _output.WriteLine("Count | Mode | Read(ms / bytes) | Update(ms / bytes) | RejectCand(ms / bytes)");

        foreach (var count in new[] { 1_000, 10_000 })
        {
            var readSnap = runtime.GetSnapshot();
            long directScalarReadBytes = 0;
            long nestedJsonReadBytes = 0;
            long directArrReadBytes = 0;
            long listJsonReadBytes = 0;

            for (var mode = 0; mode < modeNames.Length; mode++)
            {
                var (readMs, readBytes) = MeasureReads(readSnap, mode, count, scalarKey, nestedKey, directArrKey, listJsonKey, listBinKey);

                var (updMs, updBytes) = Measure(() =>
                {
                    var a = runtime.SubmitCommand(batchBenchCmd, (mode, count, false));
                    Assert.True(a.IsAdmitted);
                    var r = runtime.AdvanceTo(LogicalInstant.Zero);
                    Assert.Equal(AdvanceStatus.Completed, r.Status);
                });

                var (rejMs, rejBytes) = Measure(() =>
                {
                    var a = runtime.SubmitCommand(batchBenchCmd, (mode, count, true));
                    Assert.True(a.IsAdmitted);
                    var r = runtime.AdvanceTo(LogicalInstant.Zero);
                    Assert.Equal(AdvanceStatus.Completed, r.Status);
                });

                if (mode == 0)
                {
                    directScalarReadBytes = readBytes;
                }
                else if (mode == 1)
                {
                    nestedJsonReadBytes = readBytes;
                }
                else if (mode == 2)
                {
                    directArrReadBytes = readBytes;
                }
                else if (mode == 3)
                {
                    listJsonReadBytes = readBytes;
                }

                _output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{count} | {modeNames[mode]} | {readMs:F2}ms / {readBytes:N0}B | {updMs:F2}ms / {updBytes:N0}B | {rejMs:F2}ms / {rejBytes:N0}B"));
            }

            // 仅断言稳定、与机器速度无关的分配量级关系：Direct 读取远低于 JsonValueCodec 读取。
            Assert.True(
                directScalarReadBytes * 10 < nestedJsonReadBytes,
                $"Expected Direct<int> read allocation ({directScalarReadBytes}B) to be far less than JsonCodec ({nestedJsonReadBytes}B).");
            Assert.True(
                directArrReadBytes * 10 < listJsonReadBytes,
                $"Expected Direct<ImmutableArray<int>[256]> read allocation ({directArrReadBytes}B) to be far less than JsonCodec ({listJsonReadBytes}B).");
        }

        // 实测保留 1,000 份历史不可变快照的耗时、分配与内容不可变性。
        var retained = new StateSnapshot[1_000];
        var (retMs, retBytes) = Measure(() =>
        {
            for (var i = 0; i < retained.Length; i++)
            {
                runtime.SubmitCommand(singleCommitCmd, i % 5);
                var adv = runtime.AdvanceTo(LogicalInstant.Zero);
                Assert.Equal(AdvanceStatus.Completed, adv.Status);
                retained[i] = runtime.GetSnapshot();
            }
        });

        Assert.True(retained[^1].Revision > retained[0].Revision);
        Assert.NotEqual(retained[0].Read(scalarKey), retained[^1].Read(scalarKey));
        _output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"[R07 Snapshot Retention] retained={retained.Length} snapshots across commits: {retMs:F2}ms / {retBytes:N0}B"));
    }

    /// <summary>
    /// 验证 §7.6 R08 高密度并发待处理规模（<c>1, 64, 256, 1024</c>）：
    /// 使用固定随机种子 <c>new Random(2026)</c> 混合未来时刻、同刻微步派生、外部取消与被拒候选，
    /// 逐项核对执行顺序与独立有序预言机完全一致，并分别记录接纳、投影、取消与消费耗时。
    /// </summary>
    [Fact]
    public void HighDensityPendingWorkScale_MatchesSortedOracleAcrossScales_R08()
    {
        _output.WriteLine("[R08 High-Density Pending Scale Verification]");
        _output.WriteLine("Scale | PeakActive | Executed | Admit(ms) | Projection(ms) | Cancel(ms) | Consume(ms)");

        foreach (var scale in new[] { 1, 64, 256, 1024 })
        {
            var rng = new Random(2026);
            var observedOrder = new List<int>(scale * 2);

            var options = new RuntimeOptions
            {
                MaxPendingWork = 4096,
                MaxBoundariesPerAdvance = 4096,
                MaxWorkItemsPerAdvance = 8192,
                MaxWorkItemsPerInstant = 4096,
                MaxMicrostepPerInstant = 64,
                CommitHistoryCapacity = 64,
            };

            var builder = new RuntimeBuilder(options);
            var ns = new NamespaceId("bench.r08");
            var p = builder.RegisterParticipant(ns, new SymbolName("scheduler"));
            var owner = builder.RegisterOwner(ns, new SymbolName("state"), p);
            var countKey = builder.RegisterDirectState(owner, new SymbolName("executed_count"), 0);

            var dummyRejectedCmd = builder.RegisterCommand<int>(
                ns,
                new SymbolName("rejected_dummy"),
                p,
                (_, _) => CommandResult.Accept(),
                allowExternalSubmission: false,
                allowedDeferredCallers: [p]);

            CommandKey<ScaleWorkPayload> workCmd = default;
            workCmd = builder.RegisterCommand<ScaleWorkPayload>(
                ns,
                new SymbolName("scale_work"),
                p,
                (ctx, payload) =>
                {
                    if (!payload.IsFollowUp && payload.Tag % 7 == 0)
                    {
                        // 被拒候选暂存的无效工作不得执行，且不得污染 OrderSequence。
                        var rej = ctx.TryCandidate(
                            CandidateValidationMode.Local,
                            c =>
                            {
                                c.Defer(dummyRejectedCmd, payload.Tag, c.CurrentInstant + TimeSpan.FromSeconds(1));
                                return ParticipantResult.Reject("scale.probe_reject", "discard");
                            });
                        Assert.True(rej.IsRejected);
                    }

                    if (!payload.IsFollowUp && payload.Tag % 5 == 0)
                    {
                        ctx.Defer(workCmd, new ScaleWorkPayload(payload.Tag + 100_000, IsFollowUp: true));
                    }

                    var prev = ctx.ReadBefore(countKey);
                    ctx.Write(countKey, checked(prev + 1));
                    observedOrder.Add(payload.Tag);
                    return CommandResult.Accept();
                },
                allowExternalSubmission: true,
                allowedDeferredCallers: [p]);

            using var runtime = builder.Build();

            var admitted = new List<(WorkId Id, WorkOrderKey Key, int Tag)>(scale);
            var oracle = new SortedSet<(LogicalInstant EffectiveAt, long Microstep, long OrderSeq, int Tag)>();

            // 1. 接纳阶段计时
            var swAdmit = Stopwatch.StartNew();
            for (var i = 0; i < scale; i++)
            {
                var offsetSec = i % 4 == 0 ? 0 : rng.Next(1, 61);
                var eff = LogicalInstant.Zero + TimeSpan.FromSeconds(offsetSec);
                var receipt = runtime.SubmitCommand(workCmd, new ScaleWorkPayload(i, IsFollowUp: false), eff);
                Assert.True(receipt.IsAdmitted);

                var orderKey = new WorkOrderKey(eff, 0, receipt.OrderSequence!.Value);
                admitted.Add((receipt.WorkId!.Value, orderKey, i));
                oracle.Add((eff, 0, receipt.OrderSequence.Value, i));
            }

            swAdmit.Stop();
            var peakAfterAdmit = runtime.GetDiagnostics().PeakActivePendingCount;
            Assert.True(peakAfterAdmit >= scale, $"Expected PeakActivePendingCount >= {scale}, got {peakAfterAdmit}.");

            // 2. O(N) 诊断投影计时并校验投影顺序
            var swProj = Stopwatch.StartNew();
            var projection = runtime.GetPendingWorkSnapshot();
            swProj.Stop();
            Assert.Equal(scale, projection.Count);
            var expectedProjKeys = admitted.Select(x => x.Key).OrderBy(k => k).ToArray();
            for (var i = 0; i < scale; i++)
            {
                Assert.Equal(expectedProjKeys[i], projection[i].OrderKey);
            }

            // 3. 外部取消阶段计时（scale >= 16 时取消约 10%）
            var toCancelCount = scale >= 16 ? scale / 10 : 0;
            var swCancel = Stopwatch.StartNew();
            for (var i = 0; i < toCancelCount; i++)
            {
                var victim = admitted[i * 10 + 1];
                var cancelReceipt = runtime.CancelExternalWork(victim.Id);
                Assert.Equal(ExternalCancelStatus.Cancelled, cancelReceipt.Status);
                Assert.True(oracle.Remove((victim.Key.EffectiveAt, victim.Key.Microstep, victim.Key.OrderSequence, victim.Tag)));
            }

            swCancel.Stop();

            // 4. 运行独立排序预言机生成精确预期执行序列（含同刻 microstep=1 派生项）
            long oracleOrderSeq = scale;
            var expectedExecutionOrder = new List<int>(oracle.Count * 2);
            while (oracle.Count > 0)
            {
                var min = oracle.Min;
                oracle.Remove(min);
                expectedExecutionOrder.Add(min.Tag);

                var isFollowUp = min.Tag >= 100_000;
                if (!isFollowUp && min.Tag % 5 == 0)
                {
                    oracleOrderSeq++;
                    oracle.Add((min.EffectiveAt, 1, oracleOrderSeq, min.Tag + 100_000));
                }
            }

            // 5. 推进并消费全部工作项计时
            var swConsume = Stopwatch.StartNew();
            var adv = runtime.AdvanceTo(LogicalInstant.Zero + TimeSpan.FromSeconds(120));
            swConsume.Stop();

            Assert.Equal(AdvanceStatus.Completed, adv.Status);
            Assert.Equal(expectedExecutionOrder, observedOrder);
            Assert.Equal(expectedExecutionOrder.Count, runtime.GetSnapshot().Read(countKey));
            Assert.Equal(0, runtime.GetDiagnostics().ActivePendingCount);

            _output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{scale,5} | {runtime.GetDiagnostics().PeakActivePendingCount,10} | {observedOrder.Count,8} | {swAdmit.Elapsed.TotalMilliseconds,9:F2} | {swProj.Elapsed.TotalMilliseconds,14:F2} | {swCancel.Elapsed.TotalMilliseconds,10:F2} | {swConsume.Elapsed.TotalMilliseconds,11:F2}"));
        }
    }

    /// <summary>
    /// 验证 R09 连续时间推进下的公平并发接纳与有界延迟：
    /// 当推进处于第 1 个边界事务时并发入队 16 条外部提交，
    /// <see cref="AdvanceIngressPolicy.YieldOnWaitingIngress"/> 在当前安全提交边界立即按 FIFO 全部接纳并让渡，
    /// <see cref="AdvanceIngressPolicy.AdmitAndContinue"/> 在当前安全边界全部接纳并继续完成目标推进。
    /// </summary>
    [Fact]
    public async Task FairIngressUnderContinuousAdvance_BoundedLatencyAndFifoOrder_R09()
    {
        const int batchSize = 16;

        var yieldResult = await RunConcurrentIngressProbeAsync(AdvanceIngressPolicy.YieldOnWaitingIngress, batchSize);
        Assert.Equal(AdvanceStatus.Yielded, yieldResult.Receipt.Status);
        Assert.Equal(1, yieldResult.Receipt.BoundariesExecuted);
        Assert.Equal(batchSize, yieldResult.Receipt.AdmittedDuringAdvanceCount);
        Assert.Equal(Enumerable.Range(0, batchSize).ToArray(), yieldResult.AdmittedOrder);

        var continueResult = await RunConcurrentIngressProbeAsync(AdvanceIngressPolicy.AdmitAndContinue, batchSize);
        Assert.Equal(AdvanceStatus.Completed, continueResult.Receipt.Status);
        Assert.Equal(200, continueResult.Receipt.BoundariesExecuted);
        Assert.Equal(batchSize, continueResult.Receipt.AdmittedDuringAdvanceCount);
        Assert.Equal(batchSize, continueResult.ExecutedPingCount);
        Assert.Equal(Enumerable.Range(0, batchSize).ToArray(), continueResult.AdmittedOrder);

        _output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"[R09 Fair Ingress] batch={batchSize} | YieldOnWaitingIngress: drainLatency={yieldResult.DrainLatencyMs:F2}ms (stopped at boundary {yieldResult.Receipt.BoundariesExecuted}) | AdmitAndContinue: drainLatency={continueResult.DrainLatencyMs:F2}ms (completed {continueResult.Receipt.BoundariesExecuted} boundaries)"));
    }

    /// <summary>
    /// 验证 §10.1 长时稳定性（7 逻辑天 = 10,080 分钟）：
    /// 连续自主运行设备控制参考应用并开启有界提交历史（<c>CommitHistoryCapacity = 64</c>），
    /// 确认活跃待处理工作始终有界（&lt;= 4）、提交历史严格有界且正确报告 <c>HasGap == true</c>、最终状态精确确定。
    /// </summary>
    [Fact]
    public void LongRunStability_SevenLogicalDaysAutonomousDeviceControl()
    {
        var options = new RuntimeOptions
        {
            CommitHistoryCapacity = 64,
            MaxBoundariesPerAdvance = 8192,
            MaxWorkItemsPerAdvance = 8192,
        };

        using var model = DeviceControlModel.Create(options);
        var target = LogicalInstant.Zero + TimeSpan.FromDays(7);

        var sw = Stopwatch.StartNew();
        var receipt = model.Runtime.AdvanceTo(target);
        sw.Stop();

        Assert.Equal(AdvanceStatus.Completed, receipt.Status);
        Assert.Equal(target, receipt.EndInstant);
        Assert.Equal(RuntimeStatus.Running, model.Runtime.Status);

        // 精确数学解：T=0..10 (10min Processing -> Output=30, Temp=40, Cooling) +
        // 1007 个 10min 周期 (5min Cooling + 5min Processing, 每周期 Output +15) -> Output = 15,135。
        var finalState = model.ReadState();
        Assert.Equal(40, finalState.Temperature);
        Assert.Equal(15_135, finalState.Output);
        Assert.Equal(DeviceMode.Cooling, finalState.Mode);
        Assert.Equal(20, finalState.Allocation);
        Assert.Equal(100, finalState.Capacity);
        Assert.Equal(2015, receipt.BoundariesExecuted);
        Assert.Equal(1007, receipt.WorkItemsExecuted);
        Assert.Equal(3022, receipt.Commits.Length);

        var diag = model.Runtime.GetDiagnostics();
        Assert.True(diag.ActivePendingCount <= 4, $"Expected ActivePendingCount <= 4, got {diag.ActivePendingCount}.");
        Assert.True(diag.PeakActivePendingCount <= 4, $"Expected PeakActivePendingCount <= 4, got {diag.PeakActivePendingCount}.");
        Assert.Equal(0, diag.BlockedWorkCount);

        var history = model.Runtime.ReadCommitHistory(new Revision(1));
        Assert.Equal(64, history.Records.Length);
        Assert.True(history.HasGap);
        Assert.Equal(new Revision(3022 - 64 + 1), history.EarliestAvailableRevision);
        Assert.Equal(diag.Revision, history.Records[^1].Revision);

        _output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"[LongRun 7 Days] elapsed={sw.Elapsed.TotalMilliseconds:F2}ms, commits={receipt.Commits.Length}, boundaries={receipt.BoundariesExecuted}, work={receipt.WorkItemsExecuted}, peakPending={diag.PeakActivePendingCount}, output={finalState.Output}"));
    }

    /// <summary>
    /// 验证 §10.1 长时稳定性（10,000 条顺序/混合工作项）：
    /// 混合即时外部命令、未来定时命令、同刻派生微步工作与被拒试探候选，
    /// 确认精确计数等于 10,000、活跃待处理归零、历史环缓冲严格有界。
    /// </summary>
    [Fact]
    public void LongRunStability_TenThousandMixedWorkItems()
    {
        var options = new RuntimeOptions
        {
            CommitHistoryCapacity = 64,
            MaxPendingWork = 2048,
            MaxBoundariesPerAdvance = 4096,
            MaxWorkItemsPerAdvance = 16_384,
            MaxWorkItemsPerInstant = 16_384,
        };

        var builder = new RuntimeBuilder(options);
        var ns = new NamespaceId("bench.longrun");
        var p = builder.RegisterParticipant(ns, new SymbolName("counter_worker"));
        var owner = builder.RegisterOwner(ns, new SymbolName("counter_store"), p);
        var counterKey = builder.RegisterDirectState(owner, new SymbolName("counter"), 0);

        CommandKey<MixedWorkPayload> workCmd = default;
        workCmd = builder.RegisterCommand<MixedWorkPayload>(
            ns,
            new SymbolName("increment"),
            p,
            (ctx, payload) =>
            {
                if (payload.RunRejectedCandidate)
                {
                    ctx.TryCandidate(
                        CandidateValidationMode.Local,
                        c =>
                        {
                            c.Write(counterKey, -999);
                            return ParticipantResult.Reject("longrun.discard", "expected rollback");
                        });
                }

                var current = ctx.ReadBefore(counterKey);
                ctx.Write(counterKey, checked(current + 1));

                if (payload.SpawnFollowUp)
                {
                    ctx.Defer(workCmd, new MixedWorkPayload(SpawnFollowUp: false, RunRejectedCandidate: false));
                }

                return CommandResult.Accept();
            },
            allowExternalSubmission: true,
            allowedDeferredCallers: [p]);

        using var runtime = builder.Build();
        var sw = Stopwatch.StartNew();

        // 100 波 ×（80 条外部项 + 其中 20 条各派生 1 条同刻后续项）= 10,000 条精确执行工作项。
        const int waves = 100;
        const int externalPerWave = 80;
        long totalExecuted = 0;

        for (var w = 0; w < waves; w++)
        {
            var baseTime = LogicalInstant.Zero + TimeSpan.FromSeconds(w * 2);
            var nextTime = baseTime + TimeSpan.FromSeconds(1);

            for (var i = 0; i < externalPerWave; i++)
            {
                var eff = (i & 1) == 0 ? baseTime : nextTime;
                var spawn = i < 20;
                var rejectCand = i % 10 == 0;
                var admit = runtime.SubmitCommand(workCmd, new MixedWorkPayload(spawn, rejectCand), eff);
                Assert.True(admit.IsAdmitted);
            }

            var adv = runtime.AdvanceTo(nextTime);
            Assert.Equal(AdvanceStatus.Completed, adv.Status);
            totalExecuted += adv.WorkItemsExecuted;
        }

        sw.Stop();

        Assert.Equal(10_000L, totalExecuted);
        Assert.Equal(10_000, runtime.GetSnapshot().Read(counterKey));

        var diag = runtime.GetDiagnostics();
        Assert.Equal(RuntimeStatus.Running, diag.Status);
        Assert.Equal(0, diag.ActivePendingCount);
        Assert.Equal(0, diag.BlockedWorkCount);

        var history = runtime.ReadCommitHistory(new Revision(1));
        Assert.Equal(64, history.Records.Length);
        Assert.True(history.HasGap);

        _output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"[LongRun 10,000 WorkItems] elapsed={sw.Elapsed.TotalMilliseconds:F2}ms, revision={diag.Revision}, peakPending={diag.PeakActivePendingCount}, executed={totalExecuted}"));
    }

    private sealed record MultiScaleRunResult(
        long Accumulator,
        int HighCount,
        int MediumCount,
        int LowCount,
        int HighCallbackInvocations,
        int MediumCallbackInvocations,
        int LowCallbackInvocations,
        BoundarySourceId HighSource,
        BoundarySourceId MediumSource,
        BoundarySourceId LowSource,
        RuntimeDiagnosticsSnapshot Diagnostics,
        double ElapsedMs);

    private static MultiScaleRunResult RunOneHourMultiScale(TimeSpan[] targetOffsets)
    {
        var builder = new RuntimeBuilder(new RuntimeOptions
        {
            MaxBoundariesPerAdvance = 8192,
            CommitHistoryCapacity = 32,
        });

        var ns = new NamespaceId("scale.multi");
        var contP = builder.RegisterParticipant(ns, new SymbolName("continuous"));
        var highP = builder.RegisterParticipant(ns, new SymbolName("high"));
        var medP = builder.RegisterParticipant(ns, new SymbolName("medium"));
        var lowP = builder.RegisterParticipant(ns, new SymbolName("low"));

        var contOwner = builder.RegisterOwner(ns, new SymbolName("continuous"), contP);
        var highOwner = builder.RegisterOwner(ns, new SymbolName("high"), highP);
        var medOwner = builder.RegisterOwner(ns, new SymbolName("medium"), medP);
        var lowOwner = builder.RegisterOwner(ns, new SymbolName("low"), lowP);

        var accKey = builder.RegisterDirectState(contOwner, new SymbolName("accumulator"), 0L);
        var highKey = builder.RegisterDirectState(highOwner, new SymbolName("count"), 0);
        var medKey = builder.RegisterDirectState(medOwner, new SymbolName("count"), 0);
        var lowKey = builder.RegisterDirectState(lowOwner, new SymbolName("count"), 0);

        var highGrid = builder.RegisterFixedGrid(ns, new SymbolName("grid_1s"), LogicalInstant.Zero, TimeSpan.FromSeconds(1));
        var medGrid = builder.RegisterFixedGrid(ns, new SymbolName("grid_1m"), LogicalInstant.Zero, TimeSpan.FromMinutes(1));
        var lowGrid = builder.RegisterFixedGrid(ns, new SymbolName("grid_1h"), LogicalInstant.Zero, TimeSpan.FromHours(1));

        // 连续演化速率：每秒 +2 单位（每 0.5 秒精确 +1 单位，支持半秒纯截断边界精确检验）。
        const long halfSecondTicks = TimeSpan.TicksPerSecond / 2;
        builder.RegisterIntervalEvolver(
            new SymbolName("accumulate"),
            contP,
            (ctx, interval, _) =>
            {
                if (interval.Duration.Ticks % halfSecondTicks != 0)
                {
                    throw new InvalidOperationException($"Unexpected sub-half-second interval: {interval.Duration.Ticks} ticks.");
                }

                var delta = interval.Duration.Ticks / halfSecondTicks;
                ctx.Write(accKey, checked(ctx.ReadBefore(accKey) + delta));
                return ParticipantResult.Accept();
            });

        var highInvocations = 0;
        var medInvocations = 0;
        var lowInvocations = 0;

        builder.RegisterBoundaryCoordinator(
            new SymbolName("high_coord"),
            highP,
            BoundaryTrigger.OnSources(highGrid),
            (ctx, _) =>
            {
                highInvocations++;
                ctx.Write(highKey, checked(ctx.ReadCurrent(highKey) + 1));
                return ParticipantResult.Accept();
            });

        builder.RegisterBoundaryCoordinator(
            new SymbolName("medium_coord"),
            medP,
            BoundaryTrigger.OnSources(medGrid),
            (ctx, _) =>
            {
                medInvocations++;
                ctx.Write(medKey, checked(ctx.ReadCurrent(medKey) + 1));
                return ParticipantResult.Accept();
            });

        builder.RegisterBoundaryCoordinator(
            new SymbolName("low_coord"),
            lowP,
            BoundaryTrigger.OnSources(lowGrid),
            (ctx, _) =>
            {
                lowInvocations++;
                ctx.Write(lowKey, checked(ctx.ReadCurrent(lowKey) + 1));
                return ParticipantResult.Accept();
            });

        using var runtime = builder.Build();
        var sw = Stopwatch.StartNew();
        foreach (var offset in targetOffsets)
        {
            var r = runtime.AdvanceTo(LogicalInstant.Zero + offset);
            Assert.Equal(AdvanceStatus.Completed, r.Status);
        }

        sw.Stop();

        var snap = runtime.GetSnapshot();
        return new MultiScaleRunResult(
            snap.Read(accKey),
            snap.Read(highKey),
            snap.Read(medKey),
            snap.Read(lowKey),
            highInvocations,
            medInvocations,
            lowInvocations,
            highGrid,
            medGrid,
            lowGrid,
            runtime.GetDiagnostics(),
            sw.Elapsed.TotalMilliseconds);
    }

    private static (int A, int B) RunCommutativePair(bool reverseOrder, TimeSpan[] targets)
    {
        var builder = new RuntimeBuilder();
        var ns = new NamespaceId("scale.comm");
        var pA = builder.RegisterParticipant(ns, new SymbolName("part_a"));
        var pB = builder.RegisterParticipant(ns, new SymbolName("part_b"));
        var oA = builder.RegisterOwner(ns, new SymbolName("owner_a"), pA);
        var oB = builder.RegisterOwner(ns, new SymbolName("owner_b"), pB);

        var keyA = builder.RegisterDirectState(oA, new SymbolName("val_a"), 10);
        var keyB = builder.RegisterDirectState(oB, new SymbolName("val_b"), 20);

        void RegisterA(int order) => builder.RegisterIntervalEvolver(
            new SymbolName("evolver_a"),
            pA,
            (ctx, interval, _) =>
            {
                var min = checked((int)(interval.Duration.Ticks / TimeSpan.TicksPerMinute));
                ctx.Write(keyA, checked(ctx.ReadBefore(keyA) + 3 * min));
                return ParticipantResult.Accept();
            },
            order);

        void RegisterB(int order) => builder.RegisterIntervalEvolver(
            new SymbolName("evolver_b"),
            pB,
            (ctx, interval, _) =>
            {
                var min = checked((int)(interval.Duration.Ticks / TimeSpan.TicksPerMinute));
                ctx.Write(keyB, checked(ctx.ReadBefore(keyB) + 5 * min));
                return ParticipantResult.Accept();
            },
            order);

        if (reverseOrder)
        {
            RegisterB(order: 1);
            RegisterA(order: 2);
        }
        else
        {
            RegisterA(order: 1);
            RegisterB(order: 2);
        }

        using var runtime = builder.Build();
        foreach (var target in targets)
        {
            Assert.Equal(AdvanceStatus.Completed, runtime.AdvanceTo(LogicalInstant.Zero + target).Status);
        }

        var snap = runtime.GetSnapshot();
        return (snap.Read(keyA), snap.Read(keyB));
    }

    private static (int Primary, int Secondary) RunCoupledJoint(TimeSpan[] targets)
    {
        var builder = new RuntimeBuilder();
        var ns = new NamespaceId("scale.coupled");
        var primaryP = builder.RegisterParticipant(ns, new SymbolName("primary"));
        var secondaryP = builder.RegisterParticipant(ns, new SymbolName("secondary"));
        var primaryOwner = builder.RegisterOwner(ns, new SymbolName("primary"), primaryP);
        var secondaryOwner = builder.RegisterOwner(ns, new SymbolName("secondary"), secondaryP);

        var primaryKey = builder.RegisterDirectState(primaryOwner, new SymbolName("level"), 0);
        var secondaryKey = builder.RegisterDirectState(secondaryOwner, new SymbolName("level"), 0);

        var applyDeltaOp = builder.RegisterParticipantOperation<int, int>(
            ns,
            new SymbolName("apply_coupled_delta"),
            secondaryP,
            (ctx, delta) =>
            {
                var next = checked(ctx.ReadBefore(secondaryKey) + delta);
                ctx.Write(secondaryKey, next);
                return ParticipantResult<int>.Accept(next);
            },
            allowedCallers: [primaryP]);

        builder.RegisterIntervalEvolver(
            new SymbolName("joint_evolution"),
            primaryP,
            (ctx, interval, _) =>
            {
                var min = checked((int)(interval.Duration.Ticks / TimeSpan.TicksPerMinute));
                var nextPrimary = checked(ctx.ReadBefore(primaryKey) + 10 * min);
                ctx.Write(primaryKey, nextPrimary);
                var res = ctx.Invoke(applyDeltaOp, nextPrimary);
                return res.IsAccepted ? ParticipantResult.Accept() : ParticipantResult.Reject(res.Rejection!.Value);
            });

        using var runtime = builder.Build();
        foreach (var target in targets)
        {
            Assert.Equal(AdvanceStatus.Completed, runtime.AdvanceTo(LogicalInstant.Zero + target).Status);
        }

        var snap = runtime.GetSnapshot();
        return (snap.Read(primaryKey), snap.Read(secondaryKey));
    }

    private sealed record IngressProbeResult(
        AdvanceReceipt Receipt,
        int[] AdmittedOrder,
        int ExecutedPingCount,
        double DrainLatencyMs);

    private static async Task<IngressProbeResult> RunConcurrentIngressProbeAsync(AdvanceIngressPolicy policy, int batchSize)
    {
        using var enteredBoundary1 = new ManualResetEventSlim(false);
        using var allEnqueued = new ManualResetEventSlim(false);
        var hooked = 0;

        var builder = new RuntimeBuilder(new RuntimeOptions
        {
            MaxBoundariesPerAdvance = 512,
            MaxIngressQueueCapacity = 128,
            MaxIngressAdmissionsPerDrain = 64,
            CommitHistoryCapacity = 32,
        });

        var ns = new NamespaceId("bench.r09");
        var p = builder.RegisterParticipant(ns, new SymbolName("worker"));
        var owner = builder.RegisterOwner(ns, new SymbolName("store"), p);
        var pingCountKey = builder.RegisterDirectState(owner, new SymbolName("pings"), 0);

        builder.RegisterFixedGrid(ns, new SymbolName("grid_1s"), LogicalInstant.Zero, TimeSpan.FromSeconds(1));
        builder.RegisterIntervalEvolver(
            new SymbolName("gate_evolver"),
            p,
            (_, _, _) =>
            {
                if (Interlocked.Exchange(ref hooked, 1) == 0)
                {
                    enteredBoundary1.Set();
                    Assert.True(allEnqueued.Wait(TimeSpan.FromSeconds(5)));
                }

                return ParticipantResult.Accept();
            });

        var pingCmd = builder.RegisterCommand<int>(
            ns,
            new SymbolName("ping"),
            p,
            (ctx, _) =>
            {
                ctx.Write(pingCountKey, checked(ctx.ReadBefore(pingCountKey) + 1));
                return CommandResult.Accept();
            },
            allowExternalSubmission: true);

        using var runtime = builder.Build();

        var admissionTasks = new Task<AdmissionReceipt>[batchSize];
        var swDrain = new Stopwatch();
        var submitter = Task.Run(() =>
        {
            Assert.True(enteredBoundary1.Wait(TimeSpan.FromSeconds(5)));
            swDrain.Start();
            for (var i = 0; i < batchSize; i++)
            {
                admissionTasks[i] = runtime.SubmitCommandAsync(pingCmd, i);
            }

            Assert.Equal(batchSize, runtime.GetDiagnostics().BufferedIngressCount);
            allEnqueued.Set();
        });

        var receipt = runtime.AdvanceTo(
            LogicalInstant.Zero + TimeSpan.FromSeconds(200),
            new AdvanceOptions { IngressPolicy = policy });

        await submitter.WaitAsync(TimeSpan.FromSeconds(5));
        var receipts = await Task.WhenAll(admissionTasks).WaitAsync(TimeSpan.FromSeconds(5));
        swDrain.Stop();

        var pairs = receipts
            .Select((r, idx) => (Index: idx, Receipt: r))
            .ToArray();
        Assert.All(pairs, x => Assert.True(x.Receipt.IsAdmitted));

        var fifoOrder = pairs
            .OrderBy(x => x.Receipt.OrderSequence!.Value)
            .Select(x => x.Index)
            .ToArray();

        return new IngressProbeResult(
            receipt,
            fifoOrder,
            runtime.GetSnapshot().Read(pingCountKey),
            swDrain.Elapsed.TotalMilliseconds);
    }

    private static (double ElapsedMs, long AllocatedBytes) Measure(Action action)
    {
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        action();
        sw.Stop();
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        return (sw.Elapsed.TotalMilliseconds, allocAfter - allocBefore);
    }

    private static (double ElapsedMs, long AllocatedBytes) MeasureReads(
        StateSnapshot snap,
        int mode,
        int count,
        StateKey<int> scalarKey,
        StateKey<NestedMutableAggregate> nestedKey,
        StateKey<ImmutableArray<int>> directArrKey,
        StateKey<List<int>> listJsonKey,
        StateKey<List<int>> listBinKey)
    {
        long sink = 0;
        var res = Measure(() =>
        {
            switch (mode)
            {
                case 0:
                    for (var i = 0; i < count; i++)
                    {
                        sink += snap.Read(scalarKey);
                    }

                    break;
                case 1:
                    for (var i = 0; i < count; i++)
                    {
                        sink += snap.Read(nestedKey).Version;
                    }

                    break;
                case 2:
                    for (var i = 0; i < count; i++)
                    {
                        sink += snap.Read(directArrKey)[0];
                    }

                    break;
                case 3:
                    for (var i = 0; i < count; i++)
                    {
                        sink += snap.Read(listJsonKey)[0];
                    }

                    break;
                case 4:
                    for (var i = 0; i < count; i++)
                    {
                        sink += snap.Read(listBinKey)[0];
                    }

                    break;
            }
        });

        Assert.NotEqual(long.MinValue, sink);
        return res;
    }

    private static void ApplySingleUpdate(
        TransactionContext ctx,
        int mode,
        int index,
        int value,
        StateKey<int> scalarKey,
        StateKey<NestedMutableAggregate> nestedKey,
        StateKey<ImmutableArray<int>> directArrKey,
        StateKey<List<int>> listJsonKey,
        StateKey<List<int>> listBinKey)
    {
        switch (mode)
        {
            case 0:
                ctx.Write(scalarKey, value);
                break;
            case 1:
                var agg = ctx.ReadCurrent(nestedKey);
                agg.Version = value;
                agg.Metrics["cpu"] = index;
                ctx.Write(nestedKey, agg);
                break;
            case 2:
                var arr = ctx.ReadCurrent(directArrKey);
                ctx.Write(directArrKey, arr.SetItem(index, value));
                break;
            case 3:
                var lj = ctx.ReadCurrent(listJsonKey);
                lj[index] = value;
                ctx.Write(listJsonKey, lj);
                break;
            case 4:
                var lb = ctx.ReadCurrent(listBinKey);
                lb[index] = value;
                ctx.Write(listBinKey, lb);
                break;
        }
    }

    private static DelegateValueCodec<List<int>> CreateBinaryIntListCodec() =>
        new(
            list =>
            {
                var bytes = new byte[4 + list.Count * 4];
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0, 4), list.Count);
                for (var i = 0; i < list.Count; i++)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4 + i * 4, 4), list[i]);
                }

                return bytes;
            },
            bytes =>
            {
                var count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0, 4));
                var result = new List<int>(count);
                for (var i = 0; i < count; i++)
                {
                    result.Add(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4 + i * 4, 4)));
                }

                return result;
            });
}
