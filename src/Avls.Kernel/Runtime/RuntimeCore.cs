// Layer 1 Runtime Coordination: sole writer and publisher of the complete commit root.
using System.Collections.Immutable;
using Avls.Kernel.Messaging;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;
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
    private bool _sealed;

    internal IMessageDispatch Messages => _messages;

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
        Func<TransactionContext, T, bool> handler)
    {
        EnsureOpen();
        if (!_participants.Contains(participant)) throw new InvalidOperationException("Unknown or foreign participant.");
        return _messages.RegisterJson(participant, name, use, handler);
    }

    internal OperationKey<T> RegisterOperation<T>(Participant participant, SymbolName name, OperationUse use,
        Func<TransactionContext, T, bool> handler, Func<T, byte[]> encode, Func<byte[], T> decode)
    {
        EnsureOpen();
        if (!_participants.Contains(participant)) throw new InvalidOperationException("Unknown or foreign participant.");
        return _messages.Register(participant, name, use, handler, encode, decode);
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

internal enum AdmissionOutcome { Accepted, Rejected, Faulted, Backpressure }
internal sealed record AdmissionResult(AdmissionOutcome Outcome, WorkId? Work = null, Exception? Error = null);
internal sealed record ProcessedWork(WorkId Id, TransactionResult Result);

internal sealed class RuntimeView(CommitRoot root)
{
    internal StateSnapshot State { get; } = new(root.State);
    internal ImmutableArray<WorkRecord> Pending => root.OrderedWork().ToImmutableArray();
    internal ImmutableArray<FactRecord> Facts => root.Facts;
}

internal sealed class RuntimeCore
{
    private readonly RuntimeConfiguration _configuration;
    private readonly Func<ConstraintView, bool>[] _constraints;
    private readonly int _maxDepth;
    private readonly int _maxPending;
    private readonly int _maxFacts;
    private readonly object _gate = new();
    private CommitRoot _root;
    private TransactionSession? _executing;
    private bool _admitting;
    private Exception? _admissionFault;
    private readonly AsyncLocal<QueryScope?> _queryScope = new();

    private sealed class QueryScope
    {
        internal Exception? Fault;
    }

    internal RuntimeCore(RuntimeConfiguration configuration, LogicalInstant initialTime, int maxDepth = 32,
        int maxPending = 1024, int maxFacts = 1024)
    {
        if (maxDepth <= 0) throw new ArgumentOutOfRangeException(nameof(maxDepth));
        if (maxPending <= 0) throw new ArgumentOutOfRangeException(nameof(maxPending));
        if (maxFacts <= 0) throw new ArgumentOutOfRangeException(nameof(maxFacts));
        _configuration = configuration;
        _constraints = configuration.Constraints();
        _maxDepth = maxDepth;
        _maxPending = maxPending;
        _maxFacts = maxFacts;
        _root = CommitRoot.Initial(configuration.Seal(initialTime));
        NewSession().CheckInitial();
    }

    internal StateSnapshot Snapshot => new(Volatile.Read(ref _root).State);
    internal RuntimeView View => new(Volatile.Read(ref _root));

    private void GuardQueryMutation()
    {
        if (_queryScope.Value is not QueryScope scope) return;
        var error = new InvalidOperationException("A query cannot mutate the runtime.");
        Interlocked.CompareExchange(ref scope.Fault, error, null);
        throw error;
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
        if (_executing is null && !_admitting) return null;
        var error = new InvalidOperationException("Runtime execution cannot be reentered.");
        _executing?.Poison(error);
        if (_admitting) _admissionFault ??= error;
        return error;
    }

    internal AdmissionResult Admit<T>(OperationKey<T> operation, T payload, LogicalInstant? at = null)
    {
        GuardQueryMutation();
        lock (_gate)
        {
            if (Reentry() is Exception reentry) return new(AdmissionOutcome.Faulted, Error: reentry);
            if (!_configuration.Messages.Contains(operation) || (operation.Use & OperationUse.External) == 0)
                return new(AdmissionOutcome.Rejected);
            var time = at ?? _root.State.Now;
            if (time < _root.State.Now) return new(AdmissionOutcome.Rejected);
            if (_root.Pending.Count >= _maxPending) return new(AdmissionOutcome.Backpressure);
            _admitting = true;
            _admissionFault = null;
            try
            {
                var sequence = checked(_root.Sequence + 1);
                var revision = new Revision(checked(_root.State.Revision.Value + 1));
                var id = new WorkId(_root.State.Identity, sequence);
                var work = new WorkRecord(id, operation, operation.Freeze(payload), time,
                    time == _root.State.Now ? _root.Microstep : 0, null, null);
                if (_admissionFault is not null) return new(AdmissionOutcome.Faulted, Error: _admissionFault);
                var next = _root with
                {
                    State = _root.State with { Revision = revision },
                    Pending = _root.Pending.Add(id, work),
                    Sequence = sequence,
                    Facts = []
                };
                Volatile.Write(ref _root, next);
                return new(AdmissionOutcome.Accepted, id);
            }
            catch (Exception ex) { return new(AdmissionOutcome.Faulted, Error: ex); }
            finally { _admitting = false; _admissionFault = null; }
        }
    }

    // A single explicit processing step. Failed necessary work remains pending.
    // Boundary advance, blocked state, budgets and explicit settlement are L1.3/L1.4.
    internal ProcessedWork? ProcessOne()
    {
        GuardQueryMutation();
        lock (_gate)
        {
            if (Reentry() is Exception error) throw error;
            var work = _root.OrderedWork().FirstOrDefault();
            if (work is null || work.At != _root.State.Now) return null;
            var result = Execute(work.Operation.Target,
                ctx => _configuration.Messages.Dispatch(work.Operation, work.Payload, ctx), work);
            return new ProcessedWork(work.Id, result);
        }
    }

    // L1.1 trusted spike-only entry; uses exactly the same root and session as registered work.
    internal TransactionResult Transact(Owner owner, Func<TransactionContext, bool> action)
    {
        GuardQueryMutation();
        lock (_gate)
        {
            if (Reentry() is Exception reentry) return new(TransactionOutcome.Faulted, reentry);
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
        try
        {
            var result = session.Execute(participant, action, out var next);
            if (result.Outcome == TransactionOutcome.Committed) Volatile.Write(ref _root, next);
            return result;
        }
        finally { _executing = null; }
    }
}
