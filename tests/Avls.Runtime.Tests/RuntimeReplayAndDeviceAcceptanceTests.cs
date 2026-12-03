// ============================================================================
// 模块分层：K4 - 纯内核重放与非人生设备集成验收 (Avls.Runtime.Tests)
// 文件职责：在零 Life Core 依赖前提下验证 K13 确定性重放与 K14/A20 非人生调度。
// ============================================================================

using System.Text;
using System.Text.Json;
using Avls.Kernel.Common;
using Avls.Kernel.Execution;
using Avls.Kernel.Hosting;
using Avls.Kernel.Operations;

namespace Avls.Runtime.Tests;

/// <summary>纯 Kernel 的 K4 集成验收：同输入/种子/记录外部结果可重放，且支持非人生设备调度。</summary>
public sealed class RuntimeReplayAndDeviceAcceptanceTests
{
    private static readonly DateTimeOffset Origin = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly NamespaceId Plant = new("plant");
    private static readonly ResourceId Bus = new(Plant, "grid", "power_kw");
    private static readonly ResourceId Valve = new(Plant, "manifold", "main_valve");

    /// <summary>K13 + K14 + A20：两次独立运行的非人生工业设备调度与记录 K3 外部回流产生逐字节一致轨迹。</summary>
    [Fact]
    public async Task NonLifeDeviceReplay_WithTimersResourcesAndRecordedExecution_IsBitIdentical()
    {
        var traceA = await RunIndustrialScenarioAsync(seed: 20261204);
        var traceB = await RunIndustrialScenarioAsync(seed: 20261204);

        Assert.Equal(traceA, traceB);
        Assert.Contains("pump:Paused", traceA, StringComparison.Ordinal);
        Assert.Contains("pump:Running", traceA, StringComparison.Ordinal);
        Assert.Contains("furnace:Completed", traceA, StringComparison.Ordinal);
        Assert.Contains("ext:Succeeded", traceA, StringComparison.Ordinal);
    }

    private static async Task<string> RunIndustrialScenarioAsync(int seed)
    {
        var rng = new Random(seed);
        Guid NextGuid()
        {
            var bytes = new byte[16];
            rng.NextBytes(bytes);
            return new Guid(bytes);
        }

        var pump = new OperationId(Plant, "pump");
        var radio = new OperationId(Plant, "radio");
        var furnace = new OperationId(Plant, "furnace");
        var stateLog = new StringBuilder();
        var factLog = new List<string>();
        var factSync = new object();
        var clock = new FixedStepTimeProvider();

        RuntimeCommandRegistration[] commands =
        [
            new(Plant, "init", (tx, _) =>
            {
                var ok = tx.ApplyPlan(new OperationPlan(
                    resources:
                    [
                        new(Bus, ResourceKind.Discrete, new("kw", 100)),
                        new(Valve, ResourceKind.Exclusive, new("lock", 1))
                    ],
                    starts:
                    [
                        new(pump, CanPause: true, ProgressUnit: "liters", CompletionTarget: 500),
                        new(radio, CanPause: false)
                    ],
                    allocations:
                    [
                        new(pump, Bus, new("kw", 60)),
                        new(pump, Valve, new("lock", 1)),
                        new(radio, Bus, new("kw", 10))
                    ])).IsApplied;
                if (ok) tx.PublishFact("plant.initialized");
                return ok;
            }),
            new(Plant, "pause-pump-start-furnace", (tx, _) =>
            {
                var ok = tx.ApplyPlan(new OperationPlan(
                    starts: [new(furnace, CanPause: false, ProgressUnit: "kwh", CompletionTarget: 80)],
                    changes: [new(pump, OperationTransition.Pause, "yield-power")],
                    allocations:
                    [
                        new(pump, Bus, new("kw", 0)),
                        new(pump, Valve, new("lock", 1)), // 暂停保留物理阀锁
                        new(furnace, Bus, new("kw", 80))
                    ])).IsApplied;
                if (ok)
                {
                    tx.TryScheduleTimer("furnace-check", tx.Now.AddMinutes(4), "complete-furnace");
                    tx.PublishFact("plant.switched");
                }
                return ok;
            }),
            new(Plant, "complete-furnace", (tx, _) =>
            {
                var ok = tx.ApplyPlan(new OperationPlan(
                    changes:
                    [
                        new(furnace, OperationTransition.Complete, "target-met", CompletionConfirmed: true),
                        new(pump, OperationTransition.Resume, "power-restored")
                    ],
                    allocations:
                    [
                        new(pump, Bus, new("kw", 60)),
                        new(pump, Valve, new("lock", 1))
                    ])).IsApplied;
                if (ok) tx.PublishFact("plant.restored");
                return ok;
            }),
            new(Plant, "plc-result", (tx, cmd) =>
            {
                var cap = cmd.Payload!.Value.GetProperty("result").GetProperty("kw").GetInt64();
                var ok = tx.ApplyPlan(new OperationPlan(
                    capacities: [new(Bus, new("kw", cap))])).IsApplied;
                if (ok) tx.SetState("plc_cap", JsonSerializer.SerializeToElement(cap));
                return ok;
            })
        ];

        var interval = new RuntimeIntervalRegistration(Plant, (tx, span) =>
        {
            var work = new List<OperationWork>();
            var mins = (long)span.Duration.TotalMinutes;
            if (mins <= 0) return true;
            if (tx.BaseSnapshot.FindOperation(pump)?.Status == OperationStatus.Running)
                work.Add(new(pump, "liters", mins * 10));
            if (tx.BaseSnapshot.FindOperation(furnace)?.Status == OperationStatus.Running)
                work.Add(new(furnace, "kwh", mins * 20));
            return work.Count == 0 || tx.ApplyPlan(new OperationPlan(work: work)).IsApplied;
        });

        var runtime = new RuntimeCoordinator(Origin, commands, new RuntimeBoundaryOptions(
            intervals: [interval],
            observers: [f => { lock (factSync) factLog.Add($"fact:{f.Revision}:{f.Topic}"); return ValueTask.CompletedTask; }]));
        var client = runtime.Bind(Plant);
        using var queue = new RuntimeExecutionQueue(client, "plc-result",
            new RuntimeExecutionOptions(parallelism: 1, leaseTimeout: TimeSpan.FromMinutes(1)), clock);

        void Record(string tag)
        {
            var s = runtime.GetSnapshot();
            var p = s.FindOperation(pump);
            var r = s.FindOperation(radio);
            var f = s.FindOperation(furnace);
            stateLog.AppendLine($"{tag}|rev={s.Revision}|t={s.Now:O}|cap={s.FindResource(Bus)?.Capacity.Ticks}|" +
                $"pump:{p?.Status}:{p?.Progress?.Amount}:{p?.ActiveDuration.Ticks}|" +
                $"radio:{r?.Status}:{r?.ActiveDuration.Ticks}|" +
                $"furnace:{f?.Status}:{f?.Progress?.Amount}");
        }

        Assert.Equal(RuntimeCommandStatus.Success, (await client.ExecuteAsync(new(NextGuid(), "init"))).Status);
        Record("s0");
        await runtime.AdvanceToAsync(Origin.AddMinutes(3));
        Record("s1");

        Assert.Equal(RuntimeCommandStatus.Success, (await client.ExecuteAsync(new(NextGuid(), "pause-pump-start-furnace"))).Status);
        Record("s2");

        // 外部 PLC 计算在炉子运行期间异步执行并回流记录结果
        var reqId = NextGuid();
        var adm = queue.Enqueue(new RuntimeExecutionRequest(reqId, "plc-1", runtime.GetSnapshot().Revision));
        Assert.Equal(ExecutionAdmission.Enqueued, adm.Admission);
        using var lease = queue.TryClaim();
        Assert.NotNull(lease);

        await runtime.AdvanceToAsync(Origin.AddMinutes(7)); // 触发 t=7m 的 furnace-check 定时器
        Record("s3");

        clock.Advance(TimeSpan.FromSeconds(5));
        var receipt = await lease!.CompleteAsync(JsonSerializer.SerializeToElement(new { kw = 90 }));
        stateLog.AppendLine($"ext:{receipt.Status}:{receipt.CommandResult?.Revision}");
        Record("s4");

        await runtime.AdvanceToAsync(Origin.AddMinutes(10));
        Record("s5");
        queue.Dispose();
        await runtime.DisposeAsync();
        lock (factSync)
            return stateLog + "---FACTS---" + Environment.NewLine + string.Join(Environment.NewLine, factLog);
    }

    private sealed class FixedStepTimeProvider : TimeProvider
    {
        private long _ticks = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
    }
}
