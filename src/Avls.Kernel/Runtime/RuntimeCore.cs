// Layer 1 Runtime Coordination: single root publisher for the first vertical slice.
using Avls.Kernel.Primitives;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Runtime;

internal sealed class RuntimeConfiguration
{
    private readonly StateCatalog _state = new();
    private readonly HashSet<(Owner, Owner)> _permissions = [];
    private readonly List<Func<ConstraintView, bool>> _constraints = [];
    private bool _sealed;

    internal Owner RegisterOwner(NamespaceId name) => _state.RegisterOwner(name);
    internal StateKey<T> Register<T>(Owner owner, SymbolName name, T initial,
        Func<T, byte[]> encode, Func<byte[], T> decode) =>
        _state.Register(owner, name, initial, encode, decode);

    internal StateKey<T> RegisterJson<T>(Owner owner, SymbolName name, T initial) =>
        _state.RegisterJson(owner, name, initial);

    internal void Allow(Owner caller, Owner target)
    {
        EnsureOpen();
        if (!_state.Contains(caller) || !_state.Contains(target))
            throw new InvalidOperationException("Unknown participant owner.");
        if (!_permissions.Add((caller, target))) throw new InvalidOperationException("Duplicate invocation permission.");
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
        _sealed = true;
        return root;
    }

    internal bool Contains(Owner owner) => _state.Contains(owner);
    internal bool IsAuthorized(Owner caller, Owner target) => _permissions.Contains((caller, target));
    internal Func<ConstraintView, bool>[] Constraints() => _constraints.ToArray();

    private void EnsureOpen()
    {
        if (_sealed) throw new InvalidOperationException("Runtime configuration is frozen.");
    }
}

internal sealed class RuntimeCore
{
    private readonly RuntimeConfiguration _configuration;
    private readonly Func<ConstraintView, bool>[] _constraints;
    private readonly int _maxDepth;
    private readonly object _gate = new();
    private StateRoot _root;
    private TransactionSession? _executing;

    internal RuntimeCore(RuntimeConfiguration configuration, LogicalInstant initialTime, int maxDepth = 32)
    {
        if (maxDepth <= 0) throw new ArgumentOutOfRangeException(nameof(maxDepth));
        _configuration = configuration;
        _constraints = configuration.Constraints();
        _maxDepth = maxDepth;
        _root = configuration.Seal(initialTime);
        new TransactionSession(_root, _configuration.IsAuthorized, _constraints, _maxDepth).CheckInitial();
    }

    internal StateSnapshot Snapshot => new(Volatile.Read(ref _root));

    // Trusted internal spike entry. Later messaging and scheduling must share this publication path.
    internal TransactionResult Transact(Owner owner, Func<TransactionContext, bool> action)
    {
        lock (_gate)
        {
            if (_executing is not null)
            {
                var error = new InvalidOperationException("Runtime execution cannot be reentered.");
                _executing.Poison(error);
                return new(TransactionOutcome.Faulted, error);
            }
            if (!_configuration.Contains(owner))
                return new(TransactionOutcome.Faulted, new InvalidOperationException("Foreign or unknown owner."));
            var session = new TransactionSession(_root, _configuration.IsAuthorized, _constraints, _maxDepth);
            _executing = session;
            try
            {
                var result = session.Execute(owner, action, out var next);
                if (result.Outcome == TransactionOutcome.Committed)
                    Volatile.Write(ref _root, next);
                return result;
            }
            finally { _executing = null; }
        }
    }
}
