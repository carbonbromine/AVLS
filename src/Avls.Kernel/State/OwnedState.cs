// Layer 1 State: identity, typed definitions and owned frozen values.
using System.Collections.Immutable;
using System.Text.Json;
using Avls.Kernel.Primitives;

namespace Avls.Kernel.State;

/// <summary>Opaque identity of one configured runtime instance; not a name or authority.</summary>
public sealed class RuntimeIdentity
{
    internal RuntimeIdentity() { }
}

/// <summary>Runtime-issued state ownership handle. Only registered participants can write its state.</summary>
public sealed class Owner
{
    internal Owner(RuntimeIdentity runtime, int ordinal, NamespaceId name)
    {
        Runtime = runtime;
        Ordinal = ordinal;
        Name = name;
    }

    /// <summary>Runtime scope.</summary>
    public RuntimeIdentity Runtime { get; }
    /// <summary>Stable registration ordinal within the runtime.</summary>
    public int Ordinal { get; }
    /// <summary>Non-authorizing namespace label.</summary>
    public NamespaceId Name { get; }
}

/// <summary>Non-generic identity of a registered typed state definition, used for diagnostics.</summary>
public abstract class StateKey
{
    internal StateKey(Owner owner, SymbolName name) { Owner = owner; Name = name; }
    /// <summary>State ownership scope.</summary>
    public Owner Owner { get; }
    /// <summary>Unique local name in this owner.</summary>
    public SymbolName Name { get; }
}

/// <summary>A runtime-issued typed state address with a trusted isolation codec.</summary>
public sealed class StateKey<T> : StateKey
{
    private readonly Func<T, byte[]> encode;
    private readonly Func<byte[], T> decode;

    internal StateKey(Owner owner, SymbolName name, Func<T, byte[]> encode, Func<byte[], T> decode)
        : base(owner, name)
    {
        this.encode = encode;
        this.decode = decode;
    }
    internal StateCell Freeze(T value, Revision revision)
    {
        ArgumentNullException.ThrowIfNull(value);
        var bytes = encode(value) ?? throw new InvalidOperationException("Codec returned null bytes.");
        return new StateCell(bytes, revision);
    }

    internal T Materialize(StateCell cell)
    {
        var value = decode(cell.CopyBytes());
        if (value is null) throw new InvalidOperationException("Codec returned null.");
        return value;
    }
}

// The byte array is exclusively owned. Even a trusted codec never receives its reference.
internal sealed class StateCell(byte[] bytes, Revision revision)
{
    private readonly byte[] _bytes = (byte[])bytes.Clone();
    internal Revision LastWrite { get; } = revision;
    internal byte[] CopyBytes() => (byte[])_bytes.Clone();
}

internal sealed class StateCatalog
{
    private readonly RuntimeIdentity _identity = new();
    private readonly HashSet<Owner> _owners = [];
    private readonly HashSet<(Owner, SymbolName)> _addresses = [];
    private ImmutableDictionary<StateKey, StateCell> _initial = ImmutableDictionary<StateKey, StateCell>.Empty;
    private bool _sealed;

    internal RuntimeIdentity Identity => _identity;

    internal bool Contains(Owner? owner) => owner is not null && _owners.Contains(owner);

    internal Owner RegisterOwner(NamespaceId name)
    {
        EnsureOpen();
        if (!name.IsValid) throw new ArgumentException("Invalid namespace.", nameof(name));
        var owner = new Owner(_identity, checked(_owners.Count + 1), name);
        _owners.Add(owner);
        return owner;
    }

    internal StateKey<T> Register<T>(Owner owner, SymbolName name, T initial,
        Func<T, byte[]> encode, Func<byte[], T> decode)
    {
        EnsureOpen();
        if (!Contains(owner)) throw new InvalidOperationException("Unknown or foreign owner.");
        if (!name.IsValid) throw new ArgumentException("Invalid state name.", nameof(name));
        if (_addresses.Contains((owner, name))) throw new InvalidOperationException("Duplicate state address.");
        ArgumentNullException.ThrowIfNull(encode);
        ArgumentNullException.ThrowIfNull(decode);
        var key = new StateKey<T>(owner, name, encode, decode);
        var cell = key.Freeze(initial, Revision.Zero);
        // Verify that the initial value is materializable before registration.
        _ = key.Materialize(cell);
        _initial = _initial.Add(key, cell);
        _addresses.Add((owner, name));
        return key;
    }

    // JSON is opt-in: the registering module must choose a lossless, deterministic codec
    // for its own data. This is not a general-purpose object graph cloning service.
    internal StateKey<T> RegisterJson<T>(Owner owner, SymbolName name, T initial) =>
        Register(owner, name, initial, value => JsonSerializer.SerializeToUtf8Bytes(value),
            bytes => JsonSerializer.Deserialize<T>(bytes)
                is T value ? value : throw new InvalidOperationException("Codec returned null."));

    internal StateRoot Seal(LogicalInstant initialTime)
    {
        EnsureOpen();
        _sealed = true;
        return new StateRoot(_identity, initialTime, Revision.Zero, _initial);
    }

    private void EnsureOpen()
    {
        if (_sealed) throw new InvalidOperationException("State catalog is frozen.");
    }
}

internal sealed record StateRoot(RuntimeIdentity Identity, LogicalInstant Now, Revision Revision,
    ImmutableDictionary<StateKey, StateCell> Cells);

/// <summary>A committed state-item version scoped to its exact runtime and registered address.</summary>
public readonly record struct StateVersionToken
{
    internal StateVersionToken(RuntimeIdentity scope, StateKey key, Revision revision)
    { Scope = scope; Key = key; Revision = revision; }

    /// <summary>Runtime scope; null for the invalid default token.</summary>
    public RuntimeIdentity? Scope { get; }
    /// <summary>Registered address; null for the invalid default token.</summary>
    public StateKey? Key { get; }
    /// <summary>Committed last-write revision of the item.</summary>
    public Revision Revision { get; }
}

/// <summary>Read-only state access without any mutation or scheduling authority.</summary>
public interface IStateReader
{
    /// <summary>Materialize an independent value for the registered state key.</summary>
    T Read<T>(StateKey<T> key);
}

/// <summary>Stable committed state root retained only as long as referenced.</summary>
public sealed class StateSnapshot : IStateReader
{
    private readonly StateRoot root;
    internal StateSnapshot(StateRoot root) => this.root = root;
    /// <summary>Scope of this snapshot.</summary>
    public RuntimeIdentity Identity => root.Identity;
    /// <summary>Committed logical instant.</summary>
    public LogicalInstant Now => root.Now;
    /// <summary>Committed root revision.</summary>
    public Revision Revision => root.Revision;

    /// <summary>Read a detached materialization; foreign and unregistered keys are rejected.</summary>
    public T Read<T>(StateKey<T> key) => key.Materialize(GetCell(root.Cells, key));
    /// <summary>Last committed revision that explicitly wrote the item.</summary>
    public Revision LastWrite<T>(StateKey<T> key) => GetCell(root.Cells, key).LastWrite;
    /// <summary>Create a scoped optimistic precondition for a future input.</summary>
    public StateVersionToken VersionOf<T>(StateKey<T> key) => new(root.Identity, key, LastWrite(key));

    internal static StateCell GetCell(ImmutableDictionary<StateKey, StateCell> cells, StateKey? key)
    {
        if (key is null || !cells.TryGetValue(key, out var cell))
            throw new InvalidOperationException("Unknown, null or foreign state handle.");
        return cell;
    }
}
