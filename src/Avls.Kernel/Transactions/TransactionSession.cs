// Layer 1 Transactions: private workspaces, scoped frames, explicit candidate boundaries.
using System.Collections.Immutable;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;

namespace Avls.Kernel.Transactions;

internal enum TransactionOutcome { Committed, Rejected, Faulted }

internal sealed record TransactionResult(TransactionOutcome Outcome, Exception? Error = null);

internal sealed class StateDraft(ImmutableDictionary<StateKey, StateCell> cells)
{
    internal ImmutableDictionary<StateKey, StateCell> Cells { get; set; } = cells;
    internal bool Rejected { get; set; }
}

internal sealed class TransactionFrame(Owner owner, StateDraft draft, int depth)
{
    internal Owner Owner { get; } = owner;
    internal StateDraft Draft { get; } = draft;
    internal int Depth { get; } = depth;
}

internal sealed class TransactionSession(StateRoot before, Func<Owner, Owner, bool> authorized,
    Func<ConstraintView, bool>[] constraints, int maxDepth)
{
    private readonly int _thread = Environment.CurrentManagedThreadId;
    private TransactionFrame? _active;
    private ConstraintView? _activeConstraint;
    private bool _inCandidate;
    private Exception? _fault;
    private readonly StateDraft _root = new(before.Cells);

    internal StateRoot Before => before;
    internal Exception? Fault => Volatile.Read(ref _fault);

    internal void Poison(Exception error) => Interlocked.CompareExchange(ref _fault, error, null);

    internal void CheckInitial()
    {
        if (!Validate(_root) || Fault is not null)
            throw new InvalidOperationException("Initial state violates a registered constraint.", Fault);
    }

    internal TransactionResult Execute(Owner owner, Func<TransactionContext, bool> action, out StateRoot next)
    {
        next = before;
        try
        {
            RunFrame(owner, _root, 1, action);
            if (Fault is not null) return new(TransactionOutcome.Faulted, Fault);
            var valid = !_root.Rejected && Validate(_root);
            if (Fault is not null) return new(TransactionOutcome.Faulted, Fault);
            if (!valid) return new(TransactionOutcome.Rejected);
            if (!ReferenceEquals(_root.Cells, before.Cells))
                next = before with { Cells = _root.Cells, Revision = new Revision(checked(before.Revision.Value + 1)) };
            return new(TransactionOutcome.Committed);
        }
        catch (Exception ex)
        {
            Poison(ex);
            return new(TransactionOutcome.Faulted, Fault);
        }
        finally
        {
            _active = null;
            _activeConstraint = null;
        }
    }

    private bool RunFrame(Owner owner, StateDraft draft, int depth, Func<TransactionContext, bool> action)
    {
        var old = _active;
        var frame = new TransactionFrame(owner, draft, depth);
        _active = frame;
        try
        {
            if (depth > maxDepth) throw new InvalidOperationException("Participant depth exceeded.");
            if (!action(new TransactionContext(this, frame))) draft.Rejected = true;
            return !draft.Rejected;
        }
        catch (Exception ex)
        {
            Poison(ex);
            throw;
        }
        finally { _active = old; }
    }

    internal void Guard(TransactionFrame frame)
    {
        if (Environment.CurrentManagedThreadId != _thread || !ReferenceEquals(_active, frame)
            || _activeConstraint is not null)
        {
            var error = new InvalidOperationException("Inactive, suspended or cross-thread transaction context.");
            Poison(error);
            throw error;
        }
        if (Fault is not null) throw new InvalidOperationException("Transaction already faulted.", Fault);
    }

    internal T Read<T>(TransactionFrame frame, StateKey<T> key, bool initial)
    {
        Guard(frame);
        try
        {
            return key.Materialize(StateSnapshot.GetCell(initial ? before.Cells : frame.Draft.Cells, key));
        }
        catch (Exception ex) { Poison(ex); throw; }
    }

    internal void Write<T>(TransactionFrame frame, StateKey<T> key, T value)
    {
        Guard(frame);
        try
        {
            _ = StateSnapshot.GetCell(frame.Draft.Cells, key);
            if (!ReferenceEquals(key.Owner, frame.Owner))
                throw new InvalidOperationException("State write requires the owning participant.");
            var cell = key.Freeze(value, new Revision(checked(before.Revision.Value + 1)));
            _ = key.Materialize(cell);
            frame.Draft.Cells = frame.Draft.Cells.SetItem(key, cell);
        }
        catch (Exception ex) { Poison(ex); throw; }
    }

    internal void Invoke(TransactionFrame frame, Owner target, Func<TransactionContext, bool> action)
    {
        Guard(frame);
        try
        {
            if (!authorized(frame.Owner, target)) throw new InvalidOperationException("Participant invocation is not authorized.");
            RunFrame(target, frame.Draft, checked(frame.Depth + 1), action);
        }
        catch (Exception ex) { Poison(ex); throw; }
    }

    internal bool TryCandidate(TransactionFrame frame, Func<TransactionContext, bool> action)
    {
        Guard(frame);
        if (_inCandidate)
        {
            var error = new InvalidOperationException("Nested candidate scopes are not supported.");
            Poison(error);
            throw error;
        }
        if (frame.Draft.Rejected) return false;
        var child = new StateDraft(frame.Draft.Cells);
        _inCandidate = true;
        try
        {
            var accepted = RunFrame(frame.Owner, child, frame.Depth, action)
                && Fault is null && Validate(child);
            if (Fault is not null) throw new InvalidOperationException("Candidate faulted.", Fault);
            if (!accepted) return false;
            frame.Draft.Cells = child.Cells;
            return true;
        }
        catch (Exception ex) { Poison(ex); throw; }
        finally { _inCandidate = false; }
    }

    private bool Validate(StateDraft draft)
    {
        var previous = _active;
        _active = null;
        var view = new ConstraintView(this, draft);
        _activeConstraint = view;
        try
        {
            foreach (var constraint in constraints)
                if (!constraint(view)) return false;
            return true;
        }
        catch (Exception ex) { Poison(ex); throw; }
        finally
        {
            _activeConstraint = null;
            _active = previous;
        }
    }

    internal T ReadConstraint<T>(ConstraintView view, StateDraft draft, StateKey<T> key, bool initial)
    {
        try
        {
            if (Environment.CurrentManagedThreadId != _thread || !ReferenceEquals(view, _activeConstraint))
                throw new InvalidOperationException("Constraint view is no longer active.");
            return key.Materialize(StateSnapshot.GetCell(initial ? before.Cells : draft.Cells, key));
        }
        catch (Exception ex) { Poison(ex); throw; }
    }
}

internal sealed class TransactionContext(TransactionSession session, TransactionFrame frame)
{
    internal T ReadBefore<T>(StateKey<T> key) => session.Read(frame, key, true);
    internal T ReadCurrent<T>(StateKey<T> key) => session.Read(frame, key, false);
    internal void Write<T>(StateKey<T> key, T value) => session.Write(frame, key, value);

    // Internal spike-only trusted entry; L1.2 must resolve registered handlers, not accept caller-provided code.
    internal void Invoke(Owner target, Func<TransactionContext, bool> action) => session.Invoke(frame, target, action);
    internal bool TryCandidate(Func<TransactionContext, bool> action) => session.TryCandidate(frame, action);
}

internal sealed class ConstraintView(TransactionSession session, StateDraft draft)
{
    internal T ReadBefore<T>(StateKey<T> key) => session.ReadConstraint(this, draft, key, true);
    internal T ReadCurrent<T>(StateKey<T> key) => session.ReadConstraint(this, draft, key, false);
}
