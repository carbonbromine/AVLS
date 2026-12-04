// Independent reference application; uses only public L0/L1 contracts.
using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.DeviceDemo;

internal enum DeviceMode { Processing, Cooling, Idle }
internal sealed record Decision(long Minute, DeviceMode Mode);
internal sealed record DeviceAssembly(RuntimeConfiguration Config, Participant Maintenance,
    StateKey<int> Temperature, StateKey<DeviceMode> Mode, StateKey<int> Output,
    StateKey<int> Capacity, StateKey<int> Allocation, StateKey<int> MaintenanceCount,
    OperationKey<int> SupplyChange, OperationKey<int> RequestMaintenance);
internal sealed record ScenarioResult(int Temperature, DeviceMode Mode, int Output, int Capacity,
    int Allocation, int MaintenanceCount, long Revision, Decision[] Decisions, string[] Trace);

internal static class DeviceScenario
{
    internal static LogicalInstant Minute(long minute) => new(checked(minute * TimeSpan.TicksPerMinute));
    internal static long AsMinute(LogicalInstant instant) => instant.Ticks / TimeSpan.TicksPerMinute;

    internal static DeviceAssembly Assemble()
    {
        var config = new RuntimeConfiguration();
        var thermal = config.RegisterParticipant(new NamespaceId("thermal"));
        var device = config.RegisterParticipant(new NamespaceId("device"));
        var supply = config.RegisterParticipant(new NamespaceId("supply"));
        var maintenance = config.RegisterParticipant(new NamespaceId("maintenance"));
        var thermalOwner = config.RegisterOwner(thermal, new NamespaceId("thermal"));
        var deviceOwner = config.RegisterOwner(device, new NamespaceId("device"));
        var supplyOwner = config.RegisterOwner(supply, new NamespaceId("supply"));
        var maintenanceOwner = config.RegisterOwner(maintenance, new NamespaceId("maintenance"));

        var temperature = config.RegisterJson(thermalOwner, new SymbolName("temperature"), 20);
        var mode = config.RegisterJson(deviceOwner, new SymbolName("mode"), DeviceMode.Processing);
        var output = config.RegisterJson(deviceOwner, new SymbolName("output"), 0);
        var capacity = config.RegisterJson(supplyOwner, new SymbolName("capacity"), 100);
        var allocation = config.RegisterJson(supplyOwner, new SymbolName("allocation"), 80);
        var reevaluations = config.RegisterJson(maintenanceOwner, new SymbolName("reevaluations"), 0);
        var maintenanceCount = config.RegisterJson(maintenanceOwner, new SymbolName("maintenance-count"), 0);

        config.Allow(device, supply);
        config.Allow(device, maintenance);
        config.Allow(supply, device);
        config.Allow(maintenance, device);

        var allocate = config.RegisterJsonOperation<int>(supply, new SymbolName("allocate"), OperationUse.Participant,
            (ctx, value) => { ctx.Write(allocation, value); return true; });

        OperationKey<int>? resume = null;
        var reevaluate = config.RegisterJsonOperation<int>(maintenance, new SymbolName("reevaluate"), OperationUse.Deferred,
            (ctx, _) =>
            {
                ctx.Write(reevaluations, checked(ctx.ReadCurrent(reevaluations) + 1));
                ctx.Invoke(resume!, 0);
                return true;
            });

        bool ApplyMode(TransactionContext ctx, DeviceMode next)
        {
            if (ctx.ReadCurrent(mode) == next) return true;
            ctx.Write(mode, next);
            ctx.Invoke(allocate, next switch
            {
                DeviceMode.Processing => 80,
                DeviceMode.Cooling => 20,
                DeviceMode.Idle => 0,
                _ => throw new InvalidOperationException("Unknown mode.")
            });
            ctx.RecordJsonFact(new SymbolName("decision"), new Decision(AsMinute(ctx.Now), next));
            if (next == DeviceMode.Cooling)
                ctx.Defer(reevaluate, 0, ctx.Now + TimeSpan.FromMinutes(5));
            return true;
        }

        resume = config.RegisterJsonOperation<int>(device, new SymbolName("resume"), OperationUse.Participant,
            (ctx, _) =>
            {
                if (ctx.ReadCurrent(mode) == DeviceMode.Processing) return true;
                if (ctx.TryCandidate(child => ApplyMode(child, DeviceMode.Processing))) return true;
                return ApplyMode(ctx, DeviceMode.Idle);
            });
        var forceIdle = config.RegisterJsonOperation<int>(device, new SymbolName("idle"), OperationUse.Participant,
            (ctx, _) => ApplyMode(ctx, DeviceMode.Idle));
        var supplyChange = config.RegisterJsonOperation<int>(supply, new SymbolName("capacity-change"), OperationUse.External,
            (ctx, value) =>
            {
                ctx.Write(capacity, value);
                if (ctx.ReadCurrent(allocation) > value) ctx.Invoke(forceIdle, 0);
                if (ctx.ReadCurrent(mode) == DeviceMode.Idle && value >= 80) ctx.Invoke(resume, 0);
                return true;
            });
        var requestMaintenance = config.RegisterJsonOperation<int>(maintenance, new SymbolName("service"), OperationUse.Participant,
            (ctx, _) =>
            {
                ctx.Write(maintenanceCount, checked(ctx.ReadCurrent(maintenanceCount) + 1));
                ctx.Invoke(forceIdle, 0);
                ctx.Defer(reevaluate, 0, ctx.Now + TimeSpan.FromMinutes(2));
                return true;
            });

        config.Constrain(view =>
        {
            var occupied = view.ReadCurrent(allocation);
            return occupied >= 0 && occupied <= view.ReadCurrent(capacity)
                && occupied == (view.ReadCurrent(mode) switch
                {
                    DeviceMode.Processing => 80,
                    DeviceMode.Cooling => 20,
                    DeviceMode.Idle => 0,
                    _ => -1
                })
                && (view.ReadCurrent(mode) != DeviceMode.Processing || view.ReadCurrent(temperature) < 40);
        });

        config.RegisterPrediction((view, horizon) =>
        {
            if (view.Read(mode) != DeviceMode.Processing) return null;
            var threshold = view.Now + TimeSpan.FromMinutes((40 - view.Read(temperature)) / 2);
            return threshold <= horizon ? threshold : null;
        });
        config.RegisterEvolution(thermal, (ctx, interval) =>
        {
            var duration = WholeMinutes(interval);
            var rate = ctx.ReadBefore(mode) switch { DeviceMode.Processing => 2, DeviceMode.Cooling => -2, _ => 0 };
            if (rate != 0) ctx.Write(temperature, checked(ctx.ReadBefore(temperature) + rate * duration));
            return true;
        });
        config.RegisterEvolution(device, (ctx, interval) =>
        {
            if (ctx.ReadBefore(mode) == DeviceMode.Processing)
                ctx.Write(output, checked(ctx.ReadBefore(output) + 3 * WholeMinutes(interval)));
            return true;
        });
        config.RegisterBoundary(device, (ctx, _) =>
            ctx.ReadCurrent(mode) == DeviceMode.Processing && ctx.ReadCurrent(temperature) >= 40
                ? ApplyMode(ctx, DeviceMode.Cooling) : true);

        return new DeviceAssembly(config, maintenance, temperature, mode, output, capacity, allocation,
            maintenanceCount, supplyChange, requestMaintenance);
    }

    internal static int WholeMinutes(BoundaryInterval interval)
    {
        if (interval.Duration.Ticks % TimeSpan.TicksPerMinute != 0)
            throw new InvalidOperationException("Reference model requires integer-minute boundaries.");
        return checked((int)(interval.Duration.Ticks / TimeSpan.TicksPerMinute));
    }

    internal static ScenarioResult Run(long[]? targets = null, Action<DeviceAssembly>? extend = null)
    {
        var assembly = Assemble();
        extend?.Invoke(assembly);
        var runtime = new RuntimeCore(assembly.Config, LogicalInstant.Zero);
        var trace = new List<string>();
        var decisions = new List<Decision>();

        void AdmitSupply(int capacity, long minute)
        {
            var receipt = runtime.Client.Admit(assembly.SupplyChange, capacity, Minute(minute));
            if (receipt.Outcome != AdmissionOutcome.Accepted) throw new InvalidOperationException("Supply input not accepted.");
            trace.Add(FormattableString.Invariant($"admit:{receipt.Revision!.Value.Value}:{minute}:{receipt.Work!.Value.Sequence}:{capacity}"));
        }

        AdmitSupply(50, 12);
        AdmitSupply(100, 18);
        foreach (var target in targets ?? [24])
        {
            AdvanceResult batch;
            do
            {
                batch = runtime.AdvanceTo(Minute(target));
                var ordered = batch.Boundaries.Select(b => (b.Revision.Value,
                    Text: FormattableString.Invariant($"boundary:{b.Revision.Value}:{AsMinute(b.Interval.Start)}:{AsMinute(b.Interval.End)}:{b.Interval.Reason}:{b.Result.Outcome}"),
                    b.Result))
                    .Concat(batch.Work.Select(w => (w.Revision.Value,
                        Text: FormattableString.Invariant($"work:{w.Revision.Value}:{AsMinute(w.At)}:{w.Id.Sequence}:{w.Cause?.Sequence}:{w.Operation}:{w.Result.Outcome}"),
                        w.Result))).OrderBy(x => x.Value);
                foreach (var item in ordered)
                {
                    var written = string.Join(",", item.Result.Written.Select(key =>
                        FormattableString.Invariant($"{key.Owner.Ordinal}/{key.Name}")));
                    trace.Add(item.Text + ":" + written);
                    foreach (var fact in item.Result.Facts)
                        if (fact.Name == new SymbolName("decision")) decisions.Add(fact.Read<Decision>());
                }
                if (batch.Outcome is not (AdvanceOutcome.Reached or AdvanceOutcome.BudgetExhausted))
                    throw new InvalidOperationException("Reference application failed to advance.", batch.Error);
            } while (batch.Outcome == AdvanceOutcome.BudgetExhausted);
        }
        var snapshot = runtime.Snapshot;
        var result = new ScenarioResult(snapshot.Read(assembly.Temperature), snapshot.Read(assembly.Mode),
            snapshot.Read(assembly.Output), snapshot.Read(assembly.Capacity), snapshot.Read(assembly.Allocation),
            snapshot.Read(assembly.MaintenanceCount), snapshot.Revision.Value, decisions.ToArray(), trace.ToArray());
        runtime.Close();
        return result;
    }
}
