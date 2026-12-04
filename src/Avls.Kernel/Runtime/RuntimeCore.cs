// Layer 1 Runtime Coordination: sole writer and publisher of the complete commit root.
using System.Collections.Immutable;
using Avls.Kernel.Messaging;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;
using Avls.Kernel.Scheduling;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Runtime;

internal sealed class RuntimeConfiguration
{
    private readonly StateCatalog _state = new();
    private readonly HashSet<Participant> _participants = [];
    private readonly Dictionary<Owner, Participant> _owners = [];
    private readonly HashSet<(Participant, Participant)> _permissions = [];
    private readonly List<Func<ConstraintView, bool>> _constraints = [];
    private readonly MessageRouter _messages = new();
    private readonly BoundaryPlanner _planner = new();
    private readonly List<BoundaryAction> _evolution = [];
    private readonly List<BoundaryAction> _coordination = [];
    private bool _sealed;

    internal IMessageDispatch Messages => _messages;
    internal BoundaryPlanner Planner => _planner;
    internal BoundaryAction[] Evolution() => _evolution.ToArray();
    internal BoundaryAction[] Coordination() => _coordination.ToArray();

    internal Participant RegisterParticipant(NamespaceId name)
    {
        EnsureOpen();
        if (!name.IsValid) throw new ArgumentException("Invalid participant name.", nameof(name));
        var participant = new Participant(_state.Identity, checked(_participants.Count + 1), name);
        _participants.Add(participant);
        return participant;
    }

    internal Owner RegisterOwner(Participant participant, NamespaceId name)
    {
        EnsureOpen();
        if (!_participants.Contains(participant)) throw new InvalidOperationException("Unknown or foreign participant.");
        var owner = _state.RegisterOwner(name);
        _owners.Add(owner, participant);
        return owner;
    }

    // Internal L1.1 test convenience; real extension registration is explicit.
    internal Owner RegisterOwner(NamespaceId name) => RegisterOwner(RegisterParticipant(name), name);

    internal StateKey<T> Register<T>(Owner owner, SymbolName name, T initial,
        Func<T, byte[]> encode, Func<byte[], T> decode) => _state.Register(owner, name, initial, encode, decode);

    internal StateKey<T> RegisterJson<T>(Owner owner, SymbolName name, T initial) => _state.RegisterJson(owner, name, initial);

    internal OperationKey<T> RegisterJsonOperation<T>(Participant participant, SymbolName name, OperationUse use,
        Func<TransactionContext, T, bool> handler, bool rejectIsTerminal = false)
    {
        EnsureOpen();
        if (!_participants.Contains(participant)) throw new InvalidOperationException("Unknown or foreign participant.");
        return _messages.RegisterJson(participant, name, use, handler, rejectIsTerminal);
    }

    internal OperationKey<T> RegisterOperation<T>(Participant participant, SymbolName name, OperationUse use,
        Func<TransactionContext, T, bool> handler, Func<T, byte[]> encode, Func<byte[], T> decode,
        bool rejectIsTerminal = false)
    {
        EnsureOpen();
        if (!_participants.Contains(participant)) throw new InvalidOperationException("Unknown or foreign participant.");
        return _messages.Register(participant, name, use, handler, encode, decode, rejectIsTerminal);
    }

    internal QueryKey<TRequest, TResult> RegisterJsonQuery<TRequest, TResult>(Participant participant,
        SymbolName name, bool external, Func<IStateReader, TRequest, TResult> handler)
    {
        EnsureOpen();
        if (!_participants.Contains(participant)) throw new InvalidOperationException("Unknown or foreign participant.");
        return _messages.RegisterJsonQuery(participant, name, external, handler);
    }

    internal void Allow(Participant caller, Participant target)
    {
        EnsureOpen();
        if (!_participants.Contains(caller) || !_participants.Contains(target))
            throw new InvalidOperationException("Unknown participant.");
        if (!_permissions.Add((caller, target))) throw new InvalidOperationException("Duplicate invocation permission.");
    }

    internal void Allow(Owner caller, Owner target) => Allow(ParticipantOf(caller), ParticipantOf(target));

    internal void RegisterPrediction(Func<StateSnapshot, LogicalInstant, LogicalInstant?> provider)
    {
        EnsureOpen();
        _planner.RegisterPrediction(provider);
    }

    internal void RegisterGrid(LogicalInstant origin, TimeSpan period)
    {
        EnsureOpen();
        _planner.RegisterGrid(origin, period);
    }

    internal void RegisterEvolution(Participant participant, Func<TransactionContext, BoundaryInterval, bool> handler) =>
        RegisterBoundaryAction(_evolution, participant, handler);

    internal void RegisterBoundary(Participant participant, Func<TransactionContext, BoundaryInterval, bool> handler) =>
        RegisterBoundaryAction(_coordination, participant, handler);

    private void RegisterBoundaryAction(List<BoundaryAction> actions, Participant participant,
        Func<TransactionContext, BoundaryInterval, bool> handler)
    {
        EnsureOpen();
        if (!_participants.Contains(participant)) throw new InvalidOperationException("Unknown participant.");
        ArgumentNullException.ThrowIfNull(handler);
        actions.Add(new BoundaryAction(participant, handler));
    }

    internal void Constrain(Func<ConstraintView, bool> constraint)
    {
        EnsureOpen();
        ArgumentNullException.ThrowIfNull(constraint);
        _constraints.Add(constraint);
    }

    internal StateRoot Seal(LogicalInstant initialTime)
    {
        EnsureOpen();
        var root = _state.Seal(initialTime);
        _messages.Seal();
        _planner.Seal();
        _sealed = true;
        return root;
    }

    internal Participant ParticipantOf(Owner owner) =>
        owner is not null && _owners.TryGetValue(owner, out var participant)
            ? participant : throw new InvalidOperationException("Unknown or foreign owner.");

    internal bool CanWrite(Participant participant, Owner owner) =>
        _owners.TryGetValue(owner, out var actual) && ReferenceEquals(participant, actual);

    internal bool IsAuthorized(Participant caller, Participant target) =>
        ReferenceEquals(caller, target) || _permissions.Contains((caller, target));

    internal Func<ConstraintView, bool>[] Constraints() => _constraints.ToArray();

    private void EnsureOpen()
    {
        if (_sealed) throw new InvalidOperationException("Runtime configuration is frozen.");
    }
}

internal enum AdmissionOutcome { Accepted, Rejected, Faulted, Backpressure, Cancelled, Closed }
internal sealed record AdmissionResult(AdmissionOutcome Outcome, WorkId? Work = null, Exception? Error = null,
    LogicalInstant? At = null, Revision? Revision = null);
internal sealed record ProcessedWork(WorkId Id, TransactionResult Result, bool Settled, LogicalInstant At,
    Revision Revision, WorkId? Cause, SymbolName Operation);
internal enum AdvanceOutcome { Reached, Rejected, Blocked, Faulted, BudgetExhausted, Cancelled, Closed }
internal sealed record BoundaryReceipt(BoundaryInterval Interval, TransactionResult Result, Revision Revision);
internal sealed record AdvanceResult(AdvanceOutcome Outcome, LogicalInstant Now,
    ImmutableArray<BoundaryReceipt> Boundaries, ImmutableArray<ProcessedWork> Work, Exception? Error = null);
internal sealed record RuntimeBlock(WorkId? Work, BoundaryInterval? Interval, TransactionOutcome Outcome, Exception? Error);
internal sealed record RecoveryRecord(WorkId? Work, LogicalInstant At, Revision Revision, string Action, string Reason);

internal sealed class RuntimeView(CommitRoot root)
{
    internal StateSnapshot State { get; } = new(root.State);
    internal ImmutableArray<WorkRecord> Pending => root.OrderedWork().ToImmutableArray();
    internal ImmutableArray<FactRecord> Facts => root.Facts;
    internal SettlementRecord? LastSettlement => root.LastSettlement;
}

internal sealed class RuntimeCore
{
    private readonly RuntimeConfiguration _configuration;
    private readonly Func<ConstraintView, bool>[] _constraints;
    private readonly int _maxDepth;
    private readonly int _maxPending;
    private readonly int _maxFacts;
    private readonly int _maxBoundaries;
    private readonly int _maxWorkPerInstant;
    private readonly int _maxWorkPerBatch;
    private readonly int _maxMicrosteps;
    private readonly int _maxIngress;
    private int _ingress;
    private bool _closed;
    private RecoveryRecord? _lastRecovery;
    private readonly BoundaryAction[] _evolution;
    private readonly BoundaryAction[] _coordination;
    private readonly object _gate = new();
    private CommitRoot _root;
    private TransactionSession? _executing;
    private bool _admitting;
    private Exception? _admissionFault;
    private bool _planning;
    private Exception? _planningFault;
    private RuntimeBlock? _block;
    private readonly AsyncLocal<QueryScope?> _queryScope = new();
    private readonly AsyncLocal<CallbackScope?> _callbackScope = new();
    private sealed record CallbackScope(Action<Exception> Poison);

    private sealed class QueryScope
    {
        internal Exception? Fault;
    }

    internal RuntimeCore(RuntimeConfiguration configuration, LogicalInstant initialTime, int maxDepth = 32,
        int maxPending = 1024, int maxFacts = 1024, int maxBoundaries = 128,
        int maxWorkPerInstant = 1024, int maxWorkPerBatch = 4096, int maxMicrosteps = 256, int maxIngress = 64)
    {
        if (maxDepth <= 0) throw new ArgumentOutOfRangeException(nameof(maxDepth));
        if (maxPending <= 0) throw new ArgumentOutOfRangeException(nameof(maxPending));
        if (maxFacts <= 0) throw new ArgumentOutOfRangeException(nameof(maxFacts));
        if (maxBoundaries <= 0) throw new ArgumentOutOfRangeException(nameof(maxBoundaries));
        if (maxWorkPerInstant <= 0) throw new ArgumentOutOfRangeException(nameof(maxWorkPerInstant));
        if (maxWorkPerBatch <= 0) throw new ArgumentOutOfRangeException(nameof(maxWorkPerBatch));
        if (maxMicrosteps <= 0) throw new ArgumentOutOfRangeException(nameof(maxMicrosteps));
        if (maxIngress <= 0) throw new ArgumentOutOfRangeException(nameof(maxIngress));
        _maxIngress = maxIngress;
        _configuration = configuration;
        _maxBoundaries = maxBoundaries;
        _maxWorkPerInstant = maxWorkPerInstant;
        _maxWorkPerBatch = maxWorkPerBatch;
        _maxMicrosteps = maxMicrosteps;
        _evolution = configuration.Evolution();
        _coordination = configuration.Coordination();
        _constraints = configuration.Constraints();
        _maxDepth = maxDepth;
        _maxPending = maxPending;
        _maxFacts = maxFacts;
        _root = CommitRoot.Initial(configuration.Seal(initialTime));
        NewSession().CheckInitial();
    }

    internal StateSnapshot Snapshot => new(Volatile.Read(ref _root).State);
    internal RuntimeView View => new(Volatile.Read(ref _root));
    internal RuntimeBlock? Block => Volatile.Read(ref _block);
    internal RecoveryRecord? LastRecovery => Volatile.Read(ref _lastRecovery);
    internal bool IsClosed => Volatile.Read(ref _closed);

    private void GuardQueryMutation()
    {
        if (_queryScope.Value is QueryScope scope)
        {
            var error = new InvalidOperationException("A query cannot mutate the runtime.");
            Interlocked.CompareExchange(ref scope.Fault, error, null);
            throw error;
        }
        if (_callbackScope.Value is CallbackScope callback)
        {
            var error = new InvalidOperationException("A runtime callback cannot enter the writer.");
            callback.Poison(error);
            throw error;
        }
    }

    internal TResult Query<TRequest, TResult>(QueryKey<TRequest, TResult> key, TRequest request)
    {
        if (!_configuration.Messages.ContainsQuery(key) || !key.External)
            throw new InvalidOperationException("Unknown or nonexternal query.");
        if (_queryScope.Value is not null) throw new InvalidOperationException("External query reentry is not supported.");
        var scope = new QueryScope();
        _queryScope.Value = scope;
        try
        {
            var result = _configuration.Messages.Query(key, request, Snapshot);
            if (Volatile.Read(ref scope.Fault) is Exception error) throw error;
            return result;
        }
        finally { _queryScope.Value = null; }
    }

    private Exception? Reentry()
    {
        if (_executing is null && !_admitting && !_planning) return null;
        var error = new InvalidOperationException("Runtime execution cannot be reentered.");
        _executing?.Poison(error);
        if (_admitting) _admissionFault ??= error;
        if (_planning) _planningFault ??= error;
        return error;
    }

    private bool TryEnterIngress()
    {
        while (true)
        {
            var current = Volatile.Read(ref _ingress);
            if (current >= _maxIngress) return false;
            if (Interlocked.CompareExchange(ref _ingress, current + 1, current) == current) return true;
        }
    }

    internal AdmissionResult Admit<T>(OperationKey<T> operation, T payload, LogicalInstant? at = null,
        IReadOnlyList<StateVersionToken>? preconditions = null, CancellationToken cancellationToken = default)
    {
        GuardQueryMutation();
        if (cancellationToken.IsCancellationRequested) return new(AdmissionOutcome.Cancelled);
        if (!TryEnterIngress()) return new(AdmissionOutcome.Backpressure);
        try
        {
            lock (_gate)
            {
                if (Reentry() is Exception reentry) return new(AdmissionOutcome.Faulted, Error: reentry);
                if (_closed) return new(AdmissionOutcome.Closed);
                if (cancellationToken.IsCancellationRequested) return new(AdmissionOutcome.Cancelled);
                if (!_configuration.Messages.Contains(operation) || (operation.Use & OperationUse.External) == 0)
                    return new(AdmissionOutcome.Rejected);
                var time = at ?? _root.State.Now;
                if (time < _root.State.Now) return new(AdmissionOutcome.Rejected);
                if (_root.Pending.Count >= _maxPending) return new(AdmissionOutcome.Backpressure);
                _admitting = true;
                _admissionFault = null;
                _callbackScope.Value = new CallbackScope(error => Interlocked.CompareExchange(ref _admissionFault, error, null));
                try
                {
                    if (preconditions?.Count > 1024) return new(AdmissionOutcome.Rejected);
                    var tokens = preconditions?.ToImmutableArray() ?? [];
                    foreach (var token in tokens)
                        if (!ReferenceEquals(token.Scope, _root.State.Identity) || token.Key is null
                            || !_root.State.Cells.ContainsKey(token.Key))
                            return new(AdmissionOutcome.Rejected);
                    var sequence = checked(_root.Sequence + 1);
                    var revision = new Revision(checked(_root.State.Revision.Value + 1));
                    var id = new WorkId(_root.State.Identity, sequence);
                    var work = new WorkRecord(id, operation, operation.Freeze(payload), time,
                        time == _root.State.Now ? _root.Microstep : 0, null, null, tokens);
                    if (_admissionFault is not null) return new(AdmissionOutcome.Faulted, Error: _admissionFault);
                    if (cancellationToken.IsCancellationRequested) return new(AdmissionOutcome.Cancelled);
                    var next = _root with
                    {
                        State = _root.State with { Revision = revision },
                        Pending = _root.Pending.Add(id, work),
                        Sequence = sequence,
                        Facts = []
                    };
                    Volatile.Write(ref _root, next);
                    return new(AdmissionOutcome.Accepted, id, At: time, Revision: revision);
                }
                catch (Exception ex) { return new(AdmissionOutcome.Faulted, Error: ex); }
                finally { _callbackScope.Value = null; _admitting = false; _admissionFault = null; }
            }
        }
        finally { Interlocked.Decrement(ref _ingress); }
    }

    // Single-step spike entry; uses the same processing path as AdvanceTo.
    internal ProcessedWork? ProcessOne()
    {
        GuardQueryMutation();
        lock (_gate)
        {
            if (Reentry() is Exception error) throw error;
            if (_closed) throw new InvalidOperationException("Runtime is closed.");
            if (_block is not null) throw new InvalidOperationException("Runtime is blocked; explicit retry is required.");
            var work = _root.OrderedWork().FirstOrDefault();
            if (work is null || work.At != _root.State.Now) return null;
            return Process(work);
        }
    }

    private ProcessedWork Process(WorkRecord work)
    {
        TransactionResult result;
        var settled = false;
        try
        {
            if (!work.Preconditions.IsDefaultOrEmpty && work.Preconditions.Any(token =>
                token.Key is null || !ReferenceEquals(token.Scope, _root.State.Identity)
                || !_root.State.Cells.TryGetValue(token.Key, out var cell) || cell.LastWrite != token.Revision))
            {
                result = new(TransactionOutcome.Conflict);
                Settle(work, TransactionOutcome.Conflict, "Local state precondition changed.", true);
                settled = true;
            }
            else
            {
                result = Execute(work.Operation.Target,
                    ctx => _configuration.Messages.Dispatch(work.Operation, work.Payload, ctx), work);
                settled = result.Outcome == TransactionOutcome.Committed;
                if (result.Outcome == TransactionOutcome.Rejected && work.Operation.RejectIsTerminal)
                {
                    Settle(work, TransactionOutcome.Rejected, "Registered terminal rejection.", true);
                    settled = true;
                }
            }
        }
        catch (Exception ex) { result = new(TransactionOutcome.Faulted, ex); }
        if (!settled) Volatile.Write(ref _block, new RuntimeBlock(work.Id, null, result.Outcome, result.Error));
        return new ProcessedWork(work.Id, result, settled, _root.State.Now, _root.State.Revision,
            work.Cause, work.Operation.Name);
    }

    private void Settle(WorkRecord work, TransactionOutcome outcome, string reason, bool consumeAtCurrentStep)
    {
        var revision = new Revision(checked(_root.State.Revision.Value + 1));
        var next = _root with
        {
            State = _root.State with { Revision = revision },
            Pending = _root.Pending.Remove(work.Id),
            Microstep = consumeAtCurrentStep ? work.Microstep : _root.Microstep,
            Facts = [],
            LastSettlement = new SettlementRecord(work.Id, outcome, reason, _root.State.Now, revision, work.Cause)
        };
        Volatile.Write(ref _root, next);
    }

    // Explicit trusted operator recovery. A retry never consumes the failed work.
    internal bool RetryBlocked()
    {
        GuardQueryMutation();
        lock (_gate)
        {
            if (Reentry() is Exception error) throw error;
            if (_closed || _block is null) return false;
            Volatile.Write(ref _lastRecovery, new RecoveryRecord(_block.Work, _root.State.Now,
                _root.State.Revision, "retry", "Explicit operator retry."));
            Volatile.Write(ref _block, null);
            return true;
        }
    }

    internal bool SettleBlocked(WorkId id, string reason)
    {
        GuardQueryMutation();
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        lock (_gate)
        {
            if (Reentry() is Exception error) throw error;
            if (_closed || _block?.Work != id || !_root.Pending.TryGetValue(id, out var work)) return false;
            Settle(work, _block.Outcome, reason, true);
            Volatile.Write(ref _lastRecovery, new RecoveryRecord(id, _root.State.Now,
                _root.State.Revision, "settle", reason));
            Volatile.Write(ref _block, null);
            return true;
        }
    }

    internal bool CancelPending(WorkId id)
    {
        GuardQueryMutation();
        lock (_gate)
        {
            if (Reentry() is Exception error) throw error;
            if (_closed || _block?.Work == id || !_root.Pending.TryGetValue(id, out var work) || work.Issuer is not null)
                return false;
            Settle(work, TransactionOutcome.Cancelled, "Explicit external cancellation.", false);
            return true;
        }
    }

    internal RuntimeView Close()
    {
        GuardQueryMutation();
        lock (_gate)
        {
            if (Reentry() is Exception error) throw error;
            Volatile.Write(ref _closed, true);
            return new RuntimeView(_root);
        }
    }

    internal AdvanceResult AdvanceTo(LogicalInstant target, CancellationToken cancellationToken = default)
    {
        GuardQueryMutation();
        lock (_gate)
        {
            var boundaries = ImmutableArray.CreateBuilder<BoundaryReceipt>();
            var processed = ImmutableArray.CreateBuilder<ProcessedWork>();
            AdvanceResult Finish(AdvanceOutcome outcome, Exception? error = null) =>
                new(outcome, _root.State.Now, boundaries.ToImmutable(), processed.ToImmutable(), error);

            if (Reentry() is Exception reentry) return Finish(AdvanceOutcome.Faulted, reentry);
            if (_closed) return Finish(AdvanceOutcome.Closed);
            if (cancellationToken.IsCancellationRequested) return Finish(AdvanceOutcome.Cancelled);
            if (target < _root.State.Now) return Finish(AdvanceOutcome.Rejected);
            try { _ = target - _root.State.Now; }
            catch (OverflowException ex) { return Finish(AdvanceOutcome.Rejected, ex); }
            if (_block is not null) return Finish(AdvanceOutcome.Blocked, _block.Error);

            // Budgets reset only at the next explicit drive; no automatic continuation/retry.
            var workAtInstant = 0;
            var microsteps = 0;
            long? previousMicrostep = null;
            while (true)
            {
                if (cancellationToken.IsCancellationRequested) return Finish(AdvanceOutcome.Cancelled);
                var work = _root.OrderedWork().FirstOrDefault();
                if (work is not null && work.At == _root.State.Now)
                {
                    var newStep = previousMicrostep != work.Microstep;
                    if (workAtInstant >= _maxWorkPerInstant || processed.Count >= _maxWorkPerBatch
                        || (newStep && microsteps >= _maxMicrosteps))
                        return Finish(AdvanceOutcome.BudgetExhausted);
                    if (newStep) { microsteps++; previousMicrostep = work.Microstep; }
                    var receipt = Process(work);
                    processed.Add(receipt);
                    workAtInstant++;
                    if (!receipt.Settled)
                        return Finish(receipt.Result.Outcome == TransactionOutcome.Faulted
                            ? AdvanceOutcome.Faulted : AdvanceOutcome.Blocked, receipt.Result.Error);
                    continue;
                }

                if (_root.State.Now == target) return Finish(AdvanceOutcome.Reached);
                if (boundaries.Count >= _maxBoundaries || processed.Count >= _maxWorkPerBatch)
                    return Finish(AdvanceOutcome.BudgetExhausted);

                BoundaryInterval interval;
                _planning = true;
                _planningFault = null;
                _callbackScope.Value = new CallbackScope(error => Interlocked.CompareExchange(ref _planningFault, error, null));
                try
                {
                    interval = _configuration.Planner.Plan(new StateSnapshot(_root.State), target, work?.At);
                    if (_planningFault is not null) throw _planningFault;
                }
                catch (Exception ex)
                {
                    Volatile.Write(ref _block, new RuntimeBlock(null, null, TransactionOutcome.Faulted, ex));
                    return Finish(AdvanceOutcome.Faulted, ex);
                }
                finally { _callbackScope.Value = null; _planning = false; _planningFault = null; }

                var result = ExecuteBoundary(interval);
                boundaries.Add(new BoundaryReceipt(interval, result, _root.State.Revision));
                if (result.Outcome != TransactionOutcome.Committed)
                {
                    Volatile.Write(ref _block, new RuntimeBlock(null, interval, result.Outcome, result.Error));
                    return Finish(result.Outcome == TransactionOutcome.Faulted
                        ? AdvanceOutcome.Faulted : AdvanceOutcome.Blocked, result.Error);
                }

                workAtInstant = 0;
                microsteps = 0;
                previousMicrostep = null;
            }
        }
    }

    private TransactionResult ExecuteBoundary(BoundaryInterval interval)
    {
        var session = NewSession();
        _executing = session;
        _callbackScope.Value = new CallbackScope(session.Poison);
        try
        {
            var result = session.ExecuteBoundary(interval, _evolution, _coordination, out var next);
            if (result.Outcome == TransactionOutcome.Committed) Volatile.Write(ref _root, next);
            return result;
        }
        finally { _callbackScope.Value = null; _executing = null; }
    }

    // L1.1 trusted spike-only entry; uses exactly the same root and session as registered work.
    internal TransactionResult Transact(Owner owner, Func<TransactionContext, bool> action)
    {
        GuardQueryMutation();
        lock (_gate)
        {
            if (Reentry() is Exception reentry) return new(TransactionOutcome.Faulted, reentry);
            if (_closed || _block is not null) return new(TransactionOutcome.Rejected);
            Participant participant;
            try { participant = _configuration.ParticipantOf(owner); }
            catch (Exception ex) { return new(TransactionOutcome.Faulted, ex); }
            return Execute(participant, action);
        }
    }

    private TransactionSession NewSession(WorkRecord? work = null) =>
        new(_root, _configuration.CanWrite, _configuration.IsAuthorized, _configuration.ParticipantOf,
            _configuration.Messages, _constraints, _maxDepth, _maxPending, _maxFacts, work);

    private TransactionResult Execute(Participant participant, Func<TransactionContext, bool> action, WorkRecord? work = null)
    {
        var session = NewSession(work);
        _executing = session;
        _callbackScope.Value = new CallbackScope(session.Poison);
        try
        {
            var result = session.Execute(participant, action, out var next);
            if (result.Outcome == TransactionOutcome.Committed) Volatile.Write(ref _root, next);
            return result;
        }
        finally { _callbackScope.Value = null; _executing = null; }
    }
}
