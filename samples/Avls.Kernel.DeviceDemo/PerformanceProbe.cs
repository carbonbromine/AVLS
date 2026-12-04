using System.Diagnostics;
using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.DeviceDemo;

internal sealed record LongRunResult(int Work, int Count, int PendingPeak, int PendingFinal,
    int Batches, long ElapsedMilliseconds, long AllocatedBytes, long ReadAllocatedBytes, long ReadElapsedTicks);

internal static class PerformanceProbe
{
    internal static LongRunResult Run(int workCount = 10000)
    {
        var config = new RuntimeConfiguration();
        var p = config.RegisterParticipant(new NamespaceId("probe"));
        var owner = config.RegisterOwner(p, new NamespaceId("probe"));
        var key = config.RegisterJson(owner, new SymbolName("count"), 0);
        var aggregate = config.RegisterJson(owner, new SymbolName("aggregate"), new List<List<int>> { new() { 1, 2, 3 } });
        OperationKey<int>? work = null;
        work = config.RegisterJsonOperation<int>(p, new SymbolName("work"), OperationUse.External | OperationUse.Deferred,
            (ctx, remaining) =>
            {
                ctx.Write(key, checked(ctx.ReadCurrent(key) + 1));
                if (remaining > 1) ctx.Defer(work!, remaining - 1, ctx.Now + TimeSpan.FromMinutes(1));
                return true;
            });
        var runtime = new RuntimeCore(config, LogicalInstant.Zero, maxPending: 4);
        var snapshot = runtime.Snapshot;
        _ = snapshot.Read(aggregate);
        var readStart = GC.GetAllocatedBytesForCurrentThread();
        var readClock = Stopwatch.StartNew();
        for (var i = 0; i < 1000; i++)
            if (snapshot.Read(aggregate)[0][0] != 1) throw new InvalidOperationException("Read isolation failure.");
        readClock.Stop();
        var readBytes = GC.GetAllocatedBytesForCurrentThread() - readStart;
        var startBytes = GC.GetAllocatedBytesForCurrentThread();
        var clock = Stopwatch.StartNew();
        if (runtime.Client.Admit(work, workCount).Outcome != AdmissionOutcome.Accepted)
            throw new InvalidOperationException("Probe admission failure.");
        var peak = runtime.View.Pending.Length;
        var processed = 0;
        var batches = 0;
        var target = DeviceScenario.Minute(workCount - 1);
        while (true)
        {
            var batch = runtime.AdvanceTo(target);
            batches++;
            processed += batch.Work.Length;
            foreach (var item in batch.Work) peak = Math.Max(peak, item.PendingCount);
            foreach (var item in batch.Boundaries) peak = Math.Max(peak, item.PendingCount);
            if (batch.Outcome == AdvanceOutcome.Reached) break;
            if (batch.Outcome != AdvanceOutcome.BudgetExhausted || batches > workCount + 1)
                throw new InvalidOperationException("Long-run probe failed.", batch.Error);
        }
        clock.Stop();
        return new LongRunResult(processed, runtime.Snapshot.Read(key), peak, runtime.View.Pending.Length,
            batches, clock.ElapsedMilliseconds, GC.GetAllocatedBytesForCurrentThread() - startBytes,
            readBytes, readClock.ElapsedTicks);
    }
}
