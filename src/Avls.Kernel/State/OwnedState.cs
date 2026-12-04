// Layer 1 State: identity, typed definitions and owned frozen values.
using System.Collections.Immutable;
using System.Text.Json;
using Avls.Kernel.Primitives;

namespace Avls.Kernel.State;

internal sealed class RuntimeIdentity { }

internal sealed class Owner(RuntimeIdentity runtime, int ordinal, NamespaceId name)
{
    internal RuntimeIdentity Runtime { get; } = runtime;
    internal int Ordinal { get; } = ordinal;
    internal NamespaceId Name { get; } = name;
}

// This base is deliberately internal, not a general domain object hierarchy.
internal abstract class StateKey(Owner owner, SymbolName name)
{
    internal Owner Owner { get; } = owner;
    internal SymbolName Name { get; } = name;
}

internal sealed class StateKey<T>(Owner owner, SymbolName name,
    Func<T, byte[]> encode, Func<byte[], T> decode) : StateKey(owner, name)
{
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

internal readonly record struct StateVersionToken(RuntimeIdentity? Scope, StateKey? Key, Revision Revision);

internal interface IStateReader
{
    T Read<T>(StateKey<T> key);
}

internal sealed class StateSnapshot(StateRoot root) : IStateReader
{
    internal RuntimeIdentity Identity => root.Identity;
    internal LogicalInstant Now => root.Now;
    internal Revision Revision => root.Revision;

    public T Read<T>(StateKey<T> key) => key.Materialize(GetCell(root.Cells, key));
    internal Revision LastWrite<T>(StateKey<T> key) => GetCell(root.Cells, key).LastWrite;
    internal StateVersionToken VersionOf<T>(StateKey<T> key) => new(root.Identity, key, LastWrite(key));

    internal static StateCell GetCell(ImmutableDictionary<StateKey, StateCell> cells, StateKey? key)
    {
        if (key is null || !cells.TryGetValue(key, out var cell))
            throw new InvalidOperationException("Unknown, null or foreign state handle.");
        return cell;
    }
}
