// Pure deterministic boundary selection. Scheduling never publishes or executes a root.
using Avls.Kernel.Primitives;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Scheduling;

internal sealed class BoundaryPlanner
{
    private readonly List<Func<StateSnapshot, LogicalInstant, LogicalInstant?>> _predictions = [];
    private readonly List<(LogicalInstant Origin, TimeSpan Period)> _grids = [];
    private bool _sealed;

    internal void RegisterPrediction(Func<StateSnapshot, LogicalInstant, LogicalInstant?> provider)
    {
        EnsureOpen();
        ArgumentNullException.ThrowIfNull(provider);
        _predictions.Add(provider);
    }

    internal void RegisterGrid(LogicalInstant origin, TimeSpan period)
    {
        EnsureOpen();
        if (period <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(period));
        _grids.Add((origin, period));
    }

    internal void Seal() => _sealed = true;

    internal BoundaryInterval Plan(StateSnapshot snapshot, LogicalInstant target, LogicalInstant? nextWork)
    {
        if (!_sealed) throw new InvalidOperationException("Boundary configuration is not frozen.");
        var now = snapshot.Now;
        if (target <= now) throw new ArgumentOutOfRangeException(nameof(target));
        var next = target;
        var reasons = BoundaryReason.Target;

        void Consider(LogicalInstant time, BoundaryReason reason)
        {
            if (time < next) { next = time; reasons = reason; }
            else if (time == next) reasons |= reason;
        }

        if (nextWork is LogicalInstant work)
        {
            if (work <= now) throw new InvalidOperationException("Current work must be processed before planning.");
            Consider(work, BoundaryReason.ScheduledWork);
        }
        foreach (var grid in _grids)
            if (NextGrid(now, grid.Origin, grid.Period) is LogicalInstant boundary)
                Consider(boundary, BoundaryReason.Grid);

        var horizon = next;
        foreach (var predict in _predictions)
        {
            if (predict(snapshot, horizon) is not LogicalInstant prediction) continue;
            if (prediction <= now || prediction > horizon)
                throw new InvalidOperationException("Predicted boundary must be strictly after Now and within horizon.");
            Consider(prediction, BoundaryReason.Prediction);
        }

        return new BoundaryInterval(now, next, reasons);
    }

    private static LogicalInstant? NextGrid(LogicalInstant now, LogicalInstant origin, TimeSpan period)
    {
        // Int128 avoids overflow when valid signed long coordinates straddle zero.
        var delta = (Int128)now.Ticks - origin.Ticks;
        var ticks = (Int128)period.Ticks;
        var quotient = delta / ticks;
        if (delta % ticks < 0) quotient--; // floor rather than truncation toward zero
        var next = (Int128)origin.Ticks + (quotient + 1) * ticks;
        return next > long.MaxValue ? null : new LogicalInstant(checked((long)next));
    }

    private void EnsureOpen()
    {
        if (_sealed) throw new InvalidOperationException("Boundary configuration is frozen.");
    }
}
