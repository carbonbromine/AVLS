using Avls.Kernel.DeviceDemo;

var baseline = DeviceScenario.Run();
if (baseline.Temperature != 38 || baseline.Output != 45 || baseline.Mode != DeviceMode.Cooling
    || baseline.Allocation != 20 || baseline.Capacity != 100
    || !baseline.Decisions.Select(x => x.Minute).SequenceEqual(new long[] { 10, 15, 18, 23 }))
    throw new InvalidOperationException("Baseline reference trajectory mismatch.");
Console.WriteLine(FormattableString.Invariant($"BASELINE temperature={baseline.Temperature} output={baseline.Output} mode={baseline.Mode} allocation={baseline.Allocation} capacity={baseline.Capacity} revision={baseline.Revision}"));
foreach (var decision in baseline.Decisions)
    Console.WriteLine(FormattableString.Invariant($"DECISION minute={decision.Minute} mode={decision.Mode}"));
foreach (var entry in baseline.Trace) Console.WriteLine("TRACE " + entry);
var probe = PerformanceProbe.Run();
if (probe.Work != 10000 || probe.Count != 10000 || probe.PendingPeak != 1 || probe.PendingFinal != 0)
    throw new InvalidOperationException("Long-run reference trajectory mismatch.");
Console.WriteLine(FormattableString.Invariant($"LONG_RUN work={probe.Work} count={probe.Count} peak={probe.PendingPeak} pending={probe.PendingFinal} batches={probe.Batches} elapsed_ms={probe.ElapsedMilliseconds} allocated_bytes={probe.AllocatedBytes} nested_reads_1000_allocated_bytes={probe.ReadAllocatedBytes} nested_reads_elapsed_stopwatch_ticks={probe.ReadElapsedTicks}"));

var extended = DeviceScenario.Run(extend: WearExtension.Register);
if (extended.Temperature != 38 || extended.Output != 42 || extended.Mode != DeviceMode.Processing
    || extended.Allocation != 80 || extended.Capacity != 100 || extended.MaintenanceCount != 2)
    throw new InvalidOperationException("Extension reference trajectory mismatch.");
Console.WriteLine(FormattableString.Invariant($"EXTENSION temperature={extended.Temperature} output={extended.Output} mode={extended.Mode} allocation={extended.Allocation} capacity={extended.Capacity} maintenance={extended.MaintenanceCount} revision={extended.Revision}"));
foreach (var decision in extended.Decisions)
    Console.WriteLine(FormattableString.Invariant($"EXTENSION_DECISION minute={decision.Minute} mode={decision.Mode}"));
