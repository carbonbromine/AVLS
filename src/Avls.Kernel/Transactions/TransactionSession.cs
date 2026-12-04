// Layer 1 Transactions: private complete workspaces, scoped frames and candidate boundaries.
using System.Collections.Immutable;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;

namespace Avls.Kernel.Transactions;

/// <summary>Business execution or explicit work settlement outcome.</summary>
public enum TransactionOutcome
{
    /// <summary>Successful transaction.</summary>
    Committed,
    /// <summary>Normal rule or constraint rejection.</summary>
    Rejected,
    /// <summary>Stale scoped precondition.</summary>
    Conflict,
    /// <summary>Explicit cancellation before consumption.</summary>
    Cancelled,
    /// <summary>Unexpected error or invariant violation.</summary>
    Faulted
}

/// <summary>Immutable result of a transaction attempt, not an admission receipt.</summary>
public sealed record TransactionResult
{
    internal TransactionResult(TransactionOutcome Outcome, Exception? Error = null,
        ImmutableArray<FactRecord> Facts = default, ImmutableArray<StateKey> Written = default,
        ImmutableArray<WorkId> Scheduled = default, ImmutableArray<WorkId> Cancelled = default)
    {
        this.Outcome = Outcome;
        this.Error = Error;
        this.Facts = Facts.IsDefault ? [] : Facts;
        this.Written = Written.IsDefault ? [] : Written;
        this.Scheduled = Scheduled.IsDefault ? [] : Scheduled;
        this.Cancelled = Cancelled.IsDefault ? [] : Cancelled;
    }

    /// <summary>Execution outcome.</summary>
    public TransactionOutcome Outcome { get; }
    /// <summary>Optional diagnostic exception; not authoritative domain state.</summary>
    public Exception? Error { get; }
    /// <summary>Facts published by this successful transaction.</summary>
    public ImmutableArray<FactRecord> Facts { get; }
    /// <summary>Explicitly written state addresses in stable first-write order.</summary>
    public ImmutableArray<StateKey> Written { get; }
    /// <summary>Work identities allocated in this committed transaction.</summary>
    public ImmutableArray<WorkId> Scheduled { get; }
    /// <summary>Pending work explicitly cancelled by its issuer in this committed transaction.</summary>
    public ImmutableArray<WorkId> Cancelled { get; }
}

internal sealed class StateDraft
{
    internal StateDraft(CommitRoot root)
    {
        Cells = root.State.Cells;
        Pending = root.Pending;
        Sequence = root.Sequence;
        Microstep = root.Microstep;
        Now = root.State.Now;
        Facts = [];
        Written = [];
        Scheduled = [];
        Cancelled = [];
    }

    internal StateDraft(StateDraft parent)
    {
        Cells = parent.Cells;
        Pending = parent.Pending;
        Sequence = parent.Sequence;
        Microstep = parent.Microstep;
        Now = parent.Now;
        Facts = parent.Facts;
        Written = parent.Written;
        Scheduled = parent.Scheduled;
        Cancelled = parent.Cancelled;
    }

    internal ImmutableDictionary<StateKey, StateCell> Cells { get; set; }
    internal ImmutableDictionary<WorkId, WorkRecord> Pending { get; set; }
    internal long Sequence { get; set; }
    internal long Microstep { get; set; }
    internal LogicalInstant Now { get; set; }
    internal ImmutableArray<FactRecord> Facts { get; set; }
    internal ImmutableArray<StateKey> Written { get; set; }
    internal ImmutableArray<WorkId> Scheduled { get; set; }
    internal ImmutableArray<WorkId> Cancelled { get; set; }
    internal bool Rejected { get; set; }

    internal void Merge(StateDraft child)
    {
        Cells = child.Cells;
        Pending = child.Pending;
        Sequence = child.Sequence;
        Microstep = child.Microstep;
        Now = child.Now;
        Facts = child.Facts;
        Written = child.Written;
        Scheduled = child.Scheduled;
        Cancelled = child.Cancelled;
    }
}

internal sealed class TransactionFrame(Participant participant, StateDraft draft, int depth)
{
    internal Participant Participant { get; } = participant;
    internal StateDraft Draft { get; } = draft;
    internal int Depth { get; } = depth;
}

internal sealed class TransactionSession
{
    private readonly CommitRoot _before;
    private readonly Func<Participant, Owner, bool> _canWrite;
    private readonly Func<Participant, Participant, bool> _authorized;
    private readonly Func<Owner, Participant> _participantOf;
    private readonly IMessageDispatch _dispatch;
    private readonly Func<ConstraintView, bool>[] _constraints;
    private readonly int _maxDepth;
    private readonly int _maxPending;
    private readonly int _maxFacts;
    private readonly WorkId? _cause;
    private readonly int _thread = Environment.CurrentManagedThreadId;
    private TransactionFrame? _active;
    private ConstraintView? _activeConstraint;
    private TransactionQueryView? _activeQuery;
    private bool _inCandidate;
    private Exception? _fault;
    private readonly StateDraft _root;

    internal TransactionSession(CommitRoot before, Func<Participant, Owner, bool> canWrite,
        Func<Participant, Participant, bool> authorized, Func<Owner, Participant> participantOf,
        IMessageDispatch dispatch, Func<ConstraintView, bool>[] constraints, int maxDepth,
        int maxPending, int maxFacts, WorkRecord? consume = null)
    {
        _before = before;
        _canWrite = canWrite;
        _authorized = authorized;
        _participantOf = participantOf;
        _dispatch = dispatch;
        _constraints = constraints;
        _maxDepth = maxDepth;
        _maxPending = maxPending;
        _maxFacts = maxFacts;
        _root = new StateDraft(before);
        if (consume is not null)
        {
            if (!before.Pending.TryGetValue(consume.Id, out var registered) || !ReferenceEquals(registered, consume)
                || consume.At != before.State.Now || consume.Microstep < before.Microstep)
                throw new InvalidOperationException("Invalid work consumption.");
            _root.Pending = _root.Pending.Remove(consume.Id);
            _root.Microstep = consume.Microstep;
            _cause = consume.Id;
        }
    }

    internal Exception? Fault => Volatile.Read(ref _fault);
    internal void Poison(Exception error) => Interlocked.CompareExchange(ref _fault, error, null);

    internal void CheckInitial()
    {
        if (!Validate(_root) || Fault is not null)
            throw new InvalidOperationException("Initial state violates a registered constraint.", Fault);
    }

    internal TransactionResult Execute(Participant participant, Func<TransactionContext, bool> action, out CommitRoot next) =>
        ExecuteCore(() => RunFrame(participant, _root, 1, action), out next);

    internal TransactionResult ExecuteBoundary(BoundaryInterval interval, BoundaryAction[] evolution,
        BoundaryAction[] coordination, out CommitRoot next) =>
        ExecuteCore(() =>
        {
            if (interval.Start != _before.State.Now || interval.End <= interval.Start)
                throw new InvalidOperationException("Invalid interval.");
            _ = interval.Duration;
            _root.Now = interval.End;
            _root.Microstep = 0;
            foreach (var action in evolution)
                if (!RunFrame(action.Participant, _root, 1, ctx => action.Handler(ctx, interval))) return false;
            foreach (var action in coordination)
                if (!RunFrame(action.Participant, _root, 1, ctx => action.Handler(ctx, interval))) return false;
            return true;
        }, out next);

    private TransactionResult ExecuteCore(Func<bool> action, out CommitRoot next)
    {
        next = _before;
        try
        {
            if (!action()) _root.Rejected = true;
            if (Fault is not null) return new(TransactionOutcome.Faulted, Fault);
            var valid = !_root.Rejected && Validate(_root);
            if (Fault is not null) return new(TransactionOutcome.Faulted, Fault);
            if (!valid) return new(TransactionOutcome.Rejected);
            if (!ReferenceEquals(_root.Cells, _before.State.Cells)
                || !ReferenceEquals(_root.Pending, _before.Pending)
                || _root.Sequence != _before.Sequence || _root.Microstep != _before.Microstep
                || _root.Now != _before.State.Now || !_root.Facts.IsEmpty)
            {
                var state = _before.State with
                {
                    Cells = _root.Cells, Now = _root.Now,
                    Revision = new Revision(checked(_before.State.Revision.Value + 1))
                };
                next = new CommitRoot(state, _root.Pending, _root.Sequence, _root.Microstep, _root.Facts, _before.LastSettlement);
            }
            return new(TransactionOutcome.Committed, Facts: _root.Facts, Written: _root.Written,
                Scheduled: _root.Scheduled, Cancelled: _root.Cancelled);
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
            _activeQuery = null;
        }
    }

    private bool RunFrame(Participant participant, StateDraft draft, int depth, Func<TransactionContext, bool> action)
    {
        var old = _active;
        var frame = new TransactionFrame(participant, draft, depth);
        _active = frame;
        try
        {
            if (depth > _maxDepth) throw new InvalidOperationException("Participant depth exceeded.");
            if (!action(new TransactionContext(this, frame))) draft.Rejected = true;
            return !draft.Rejected;
        }
        catch (Exception ex) { Poison(ex); throw; }
        finally { _active = old; }
    }

    internal void Guard(TransactionFrame frame)
    {
        if (Environment.CurrentManagedThreadId != _thread || !ReferenceEquals(_active, frame)
            || _activeConstraint is not null || _activeQuery is not null)
        {
            var error = new InvalidOperationException("Inactive, suspended or cross-thread transaction context.");
            Poison(error);
            throw error;
        }
        if (Fault is not null) throw new InvalidOperationException("Transaction already faulted.", Fault);
    }

    internal LogicalInstant Time(TransactionFrame frame, bool initial)
    {
        Guard(frame);
        return initial ? _before.State.Now : frame.Draft.Now;
    }

    internal Revision LastWrite<T>(TransactionFrame frame, StateKey<T> key, bool initial)
    {
        Guard(frame);
        try { return StateSnapshot.GetCell(initial ? _before.State.Cells : frame.Draft.Cells, key).LastWrite; }
        catch (Exception ex) { Poison(ex); throw; }
    }

    internal T Read<T>(TransactionFrame frame, StateKey<T> key, bool initial)
    {
        Guard(frame);
        try { return key.Materialize(StateSnapshot.GetCell(initial ? _before.State.Cells : frame.Draft.Cells, key)); }
        catch (Exception ex) { Poison(ex); throw; }
    }

    internal void Write<T>(TransactionFrame frame, StateKey<T> key, T value)
    {
        Guard(frame);
        try
        {
            _ = StateSnapshot.GetCell(frame.Draft.Cells, key);
            if (!_canWrite(frame.Participant, key.Owner))
                throw new InvalidOperationException("State write requires the owning participant.");
            var cell = key.Freeze(value, new Revision(checked(_before.State.Revision.Value + 1)));
            _ = key.Materialize(cell);
            frame.Draft.Cells = frame.Draft.Cells.SetItem(key, cell);
            if (!frame.Draft.Written.Contains(key)) frame.Draft.Written = frame.Draft.Written.Add(key);
        }
        catch (Exception ex) { Poison(ex); throw; }
    }

    private void CheckOperation(TransactionFrame frame, OperationKey? operation, OperationUse use)
    {
        if (operation is null || !_dispatch.Contains(operation) || (operation.Use & use) == 0
            || !_authorized(frame.Participant, operation.Target))
            throw new InvalidOperationException("Operation unknown, not permitted for this use, or unauthorized.");
    }

    internal void Invoke<T>(TransactionFrame frame, OperationKey<T> operation, T value)
    {
        Guard(frame);
        try
        {
            CheckOperation(frame, operation, OperationUse.Participant);
            var payload = operation.Freeze(value);
            RunFrame(operation.Target, frame.Draft, checked(frame.Depth + 1),
                context => _dispatch.Dispatch(operation, payload, context));
        }
        catch (Exception ex) { Poison(ex); throw; }
    }

    // Internal L1.1 test-only entry, never to be exposed as a public participant API.
    internal void InvokeSpike(TransactionFrame frame, Owner target, Func<TransactionContext, bool> action)
    {
        Guard(frame);
        try
        {
            var participant = _participantOf(target);
            if (!_authorized(frame.Participant, participant)) throw new InvalidOperationException("Participant invocation is not authorized.");
            RunFrame(participant, frame.Draft, checked(frame.Depth + 1), action);
        }
        catch (Exception ex) { Poison(ex); throw; }
    }

    internal WorkId Defer<T>(TransactionFrame frame, OperationKey<T> operation, T value, LogicalInstant? at)
    {
        Guard(frame);
        try
        {
            CheckOperation(frame, operation, OperationUse.Deferred);
            var time = at ?? frame.Draft.Now;
            if (time < frame.Draft.Now) throw new InvalidOperationException("Cannot schedule in the past.");
            if (frame.Draft.Pending.Count >= _maxPending) throw new InvalidOperationException("Pending work capacity exceeded.");
            var sequence = checked(frame.Draft.Sequence + 1);
            var microstep = time == frame.Draft.Now ? checked(frame.Draft.Microstep + 1) : 0;
            var id = new WorkId(_before.State.Identity, sequence);
            var work = new WorkRecord(id, operation, operation.Freeze(value), time, microstep, _cause, frame.Participant);
            frame.Draft.Pending = frame.Draft.Pending.Add(id, work);
            frame.Draft.Sequence = sequence;
            frame.Draft.Scheduled = frame.Draft.Scheduled.Add(id);
            return id;
        }
        catch (Exception ex) { Poison(ex); throw; }
    }

    internal bool Cancel(TransactionFrame frame, WorkId id)
    {
        Guard(frame);
        try
        {
            if (!ReferenceEquals(id.Scope, _before.State.Identity) || id.Sequence <= 0)
                throw new InvalidOperationException("Unknown or foreign work handle.");
            if (!frame.Draft.Pending.TryGetValue(id, out var work)) return false;
            if (!ReferenceEquals(work.Issuer, frame.Participant))
                throw new InvalidOperationException("Only the issuing participant may cancel this work.");
            frame.Draft.Pending = frame.Draft.Pending.Remove(id);
            frame.Draft.Cancelled = frame.Draft.Cancelled.Add(id);
            return true;
        }
        catch (Exception ex) { Poison(ex); throw; }
    }

    internal void RecordJsonFact<T>(TransactionFrame frame, SymbolName name, T value)
    {
        Guard(frame);
        try
        {
            if (frame.Draft.Facts.Length >= _maxFacts) throw new InvalidOperationException("Commit fact capacity exceeded.");
            frame.Draft.Facts = frame.Draft.Facts.Add(FactRecord.Json(name, value));
        }
        catch (Exception ex) { Poison(ex); throw; }
    }

    internal TResult Query<TRequest, TResult>(TransactionFrame frame, QueryKey<TRequest, TResult> key,
        TRequest request, bool initial)
    {
        Guard(frame);
        try
        {
            if (!_dispatch.ContainsQuery(key) || !_authorized(frame.Participant, key.Target))
                throw new InvalidOperationException("Unknown or unauthorized query.");
            var view = new TransactionQueryView(this, frame.Draft, initial);
            _activeQuery = view;
            try { return _dispatch.Query(key, request, view); }
            finally { _activeQuery = null; }
        }
        catch (Exception ex) { Poison(ex); throw; }
    }

    internal T ReadQuery<T>(TransactionQueryView view, StateDraft draft, StateKey<T> key, bool initial)
    {
        try
        {
            if (Environment.CurrentManagedThreadId != _thread || !ReferenceEquals(view, _activeQuery))
                throw new InvalidOperationException("Query view is no longer active.");
            return key.Materialize(StateSnapshot.GetCell(initial ? _before.State.Cells : draft.Cells, key));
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
        var child = new StateDraft(frame.Draft);
        _inCandidate = true;
        try
        {
            var accepted = RunFrame(frame.Participant, child, frame.Depth, action)
                && Fault is null && Validate(child);
            if (Fault is not null) throw new InvalidOperationException("Candidate faulted.", Fault);
            if (!accepted) return false;
            frame.Draft.Merge(child);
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
            foreach (var constraint in _constraints)
                if (!constraint(view)) return false;
            return true;
        }
        catch (Exception ex) { Poison(ex); throw; }
        finally { _activeConstraint = null; _active = previous; }
    }

    internal LogicalInstant ConstraintTime(ConstraintView view, StateDraft draft, bool initial)
    {
        if (Environment.CurrentManagedThreadId != _thread || !ReferenceEquals(view, _activeConstraint))
        {
            var error = new InvalidOperationException("Constraint view is no longer active.");
            Poison(error);
            throw error;
        }
        return initial ? _before.State.Now : draft.Now;
    }

    internal T ReadConstraint<T>(ConstraintView view, StateDraft draft, StateKey<T> key, bool initial)
    {
        try
        {
            if (Environment.CurrentManagedThreadId != _thread || !ReferenceEquals(view, _activeConstraint))
                throw new InvalidOperationException("Constraint view is no longer active.");
            return key.Materialize(StateSnapshot.GetCell(initial ? _before.State.Cells : draft.Cells, key));
        }
        catch (Exception ex) { Poison(ex); throw; }
    }
}

/// <summary>Short-lived participant capability bound to the active synchronous transaction frame.</summary>
public sealed class TransactionContext
{
    private readonly TransactionSession session;
    private readonly TransactionFrame frame;
    internal TransactionContext(TransactionSession session, TransactionFrame frame)
    { this.session = session; this.frame = frame; }
    /// <summary>Initial logical instant of the transaction.</summary>
    public LogicalInstant BeforeTime => session.Time(frame, true);
    /// <summary>Current proposed logical instant.</summary>
    public LogicalInstant Now => session.Time(frame, false);
    /// <summary>Committed initial state-item revision.</summary>
    public Revision LastWriteBefore<T>(StateKey<T> key) => session.LastWrite(frame, key, true);
    /// <summary>Draft state-item revision; not a committed external token.</summary>
    public Revision LastWriteCurrent<T>(StateKey<T> key) => session.LastWrite(frame, key, false);
    /// <summary>Read the initial committed value.</summary>
    public T ReadBefore<T>(StateKey<T> key) => session.Read(frame, key, true);
    /// <summary>Read the latest detached draft value.</summary>
    public T ReadCurrent<T>(StateKey<T> key) => session.Read(frame, key, false);
    /// <summary>Replace a state value owned by the active participant.</summary>
    public void Write<T>(StateKey<T> key, T value) => session.Write(frame, key, value);
    /// <summary>Invoke an explicitly authorized registered participant within this transaction.</summary>
    public void Invoke<T>(OperationKey<T> operation, T value) => session.Invoke(frame, operation, value);
    internal void Invoke(Owner target, Func<TransactionContext, bool> action) => session.InvokeSpike(frame, target, action);
    /// <summary>Stage necessary registered work, published only on commit.</summary>
    public WorkId Defer<T>(OperationKey<T> operation, T value, LogicalInstant? at = null) => session.Defer(frame, operation, value, at);
    /// <summary>Stage cancellation of a pending work item issued by this participant.</summary>
    public bool Cancel(WorkId id) => session.Cancel(frame, id);
    /// <summary>Stage a typed JSON fact using an explicitly suitable value type.</summary>
    public void RecordJsonFact<T>(SymbolName name, T value) => session.RecordJsonFact(frame, name, value);
    /// <summary>Execute a registered read-only query against Before.</summary>
    public TResult QueryBefore<TRequest, TResult>(QueryKey<TRequest, TResult> key, TRequest request) =>
        session.Query(frame, key, request, true);
    /// <summary>Execute a registered read-only query against Current.</summary>
    public TResult QueryCurrent<TRequest, TResult>(QueryKey<TRequest, TResult> key, TRequest request) =>
        session.Query(frame, key, request, false);
    /// <summary>Run a one-level isolated candidate and merge only on acceptance.</summary>
    public bool TryCandidate(Func<TransactionContext, bool> action) => session.TryCandidate(frame, action);
}

/// <summary>Short-lived read-only view passed to ordered final constraints.</summary>
public sealed class ConstraintView
{
    private readonly TransactionSession session;
    private readonly StateDraft draft;
    internal ConstraintView(TransactionSession session, StateDraft draft)
    { this.session = session; this.draft = draft; }
    /// <summary>Initial logical instant.</summary>
    public LogicalInstant BeforeTime => session.ConstraintTime(this, draft, true);
    /// <summary>Proposed final logical instant.</summary>
    public LogicalInstant Now => session.ConstraintTime(this, draft, false);
    /// <summary>Read initial state.</summary>
    public T ReadBefore<T>(StateKey<T> key) => session.ReadConstraint(this, draft, key, true);
    /// <summary>Read final candidate state.</summary>
    public T ReadCurrent<T>(StateKey<T> key) => session.ReadConstraint(this, draft, key, false);
}

internal sealed class TransactionQueryView(TransactionSession session, StateDraft draft, bool initial) : IStateReader
{
    public T Read<T>(StateKey<T> key) => session.ReadQuery(this, draft, key, initial);
}
