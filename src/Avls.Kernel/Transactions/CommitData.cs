// Narrow data contracts shared by the commit authority and the message router.
// No dependency on a concrete router or scheduler implementation.
using System.Collections.Immutable;
using System.Text.Json;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;

namespace Avls.Kernel.Transactions;

/// <summary>Registered module instance identity, distinct from each state owner.</summary>
public sealed class Participant
{
    internal Participant(RuntimeIdentity runtime, int ordinal, NamespaceId name)
    { Runtime = runtime; Ordinal = ordinal; Name = name; }
    /// <summary>Runtime scope.</summary>
    public RuntimeIdentity Runtime { get; }
    /// <summary>Stable participant registration ordinal.</summary>
    public int Ordinal { get; }
    /// <summary>Non-authorizing namespace label.</summary>
    public NamespaceId Name { get; }
}

/// <summary>Allowed routes for a registered mutating operation.</summary>
[Flags]
public enum OperationUse
{
    /// <summary>External input can be admitted as independent work.</summary>
    External = 1,
    /// <summary>Authorized participants may invoke it inside a transaction.</summary>
    Participant = 2,
    /// <summary>Authorized participants may defer it as necessary work.</summary>
    Deferred = 4
}

/// <summary>Registered operation identity and fixed routing policy.</summary>
public abstract class OperationKey
{
    internal OperationKey(Participant target, SymbolName name, OperationUse use, bool rejectIsTerminal)
    { Target = target; Name = name; Use = use; RejectIsTerminal = rejectIsTerminal; }
    /// <summary>Target participant.</summary>
    public Participant Target { get; }
    /// <summary>Local operation name.</summary>
    public SymbolName Name { get; }
    /// <summary>Permitted operation routes.</summary>
    public OperationUse Use { get; }
    /// <summary>Whether ordinary rejection may terminally settle an admitted work item.</summary>
    public bool RejectIsTerminal { get; }
}

/// <summary>Runtime-issued operation address with a typed payload.</summary>
public sealed class OperationKey<T> : OperationKey
{
    private readonly Func<T, byte[]> encode;
    private readonly Func<byte[], T> decode;
    internal OperationKey(Participant target, SymbolName name, OperationUse use,
        Func<T, byte[]> encode, Func<byte[], T> decode, bool rejectIsTerminal)
        : base(target, name, use, rejectIsTerminal)
    { this.encode = encode; this.decode = decode; }
    internal FrozenPayload Freeze(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var frozen = new FrozenPayload(encode(value) ?? throw new InvalidOperationException("Null payload bytes."));
        _ = Materialize(frozen);
        return frozen;
    }

    internal T Materialize(FrozenPayload payload)
    {
        var value = decode(payload.CopyBytes());
        if (value is null) throw new InvalidOperationException("Null decoded payload.");
        return value;
    }
}

internal sealed class FrozenPayload(byte[] bytes)
{
    private readonly byte[] _bytes = (byte[])bytes.Clone();
    internal byte[] CopyBytes() => (byte[])_bytes.Clone();
}

/// <summary>Registered read-only operation with typed request and response.</summary>
public sealed class QueryKey<TRequest, TResult>
{
    internal QueryKey(Participant target, SymbolName name, bool external)
    { Target = target; Name = name; External = external; }
    /// <summary>Target participant.</summary>
    public Participant Target { get; }
    /// <summary>Local query name.</summary>
    public SymbolName Name { get; }
    /// <summary>Whether the external client may invoke this query.</summary>
    public bool External { get; }
}

internal interface IMessageDispatch
{
    bool Contains(OperationKey? key);
    bool Dispatch(OperationKey key, FrozenPayload payload, TransactionContext context);
    bool ContainsQuery<TRequest, TResult>(QueryKey<TRequest, TResult>? key);
    TResult Query<TRequest, TResult>(QueryKey<TRequest, TResult> key, TRequest request, IStateReader view);
}

/// <summary>Stable runtime-scoped work coordinate, not a permission token.</summary>
public readonly record struct WorkId
{
    internal WorkId(RuntimeIdentity? scope, long sequence) { Scope = scope; Sequence = sequence; }
    /// <summary>Runtime scope, null for a default handle.</summary>
    public RuntimeIdentity? Scope { get; }
    /// <summary>Checked sequence allocated by the commit authority.</summary>
    public long Sequence { get; }
    /// <summary>Whether the coordinate is structurally valid (not necessarily pending).</summary>
    public bool IsValid => Scope is not null && Sequence > 0;
    /// <summary>Reconstruct a coordinate for a trusted state codec; runtime membership and issuer authorization still apply.</summary>
    public static WorkId Restore(RuntimeIdentity scope, long sequence)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (sequence <= 0) throw new ArgumentOutOfRangeException(nameof(sequence));
        return new WorkId(scope, sequence);
    }
}

internal sealed record WorkRecord(WorkId Id, OperationKey Operation, FrozenPayload Payload,
    LogicalInstant At, long Microstep, WorkId? Cause, Participant? Issuer,
    ImmutableArray<StateVersionToken> Preconditions = default);

/// <summary>Record of an explicit non-business work settlement.</summary>
/// <param name="Work">Settled work identity.</param>
/// <param name="Outcome">Terminal reason category.</param>
/// <param name="Reason">Human-readable disposition reason.</param>
/// <param name="At">Settlement instant.</param>
/// <param name="Revision">Settlement revision.</param>
/// <param name="Cause">Direct causal work, if any.</param>
public sealed record SettlementRecord(WorkId Work, TransactionOutcome Outcome, string Reason,
    LogicalInstant At, Revision Revision, WorkId? Cause);

/// <summary>Frozen fact from a successful transaction, with no delivery or broadcast semantics.</summary>
public sealed class FactRecord
{
    private readonly Type payloadType;
    private readonly FrozenPayload payload;
    internal FactRecord(SymbolName name, Type payloadType, FrozenPayload payload)
    { Name = name; this.payloadType = payloadType; this.payload = payload; }
    /// <summary>Fact symbol.</summary>
    public SymbolName Name { get; }

    internal static FactRecord Json<T>(SymbolName name, T value)
    {
        if (!name.IsValid) throw new ArgumentException("Invalid fact name.", nameof(name));
        ArgumentNullException.ThrowIfNull(value);
        var record = new FactRecord(name, typeof(T), new FrozenPayload(JsonSerializer.SerializeToUtf8Bytes(value)));
        _ = record.Read<T>();
        return record;
    }

    /// <summary>Materialize a detached fact payload of the declared type.</summary>
    public T Read<T>()
    {
        if (typeof(T) != payloadType) throw new InvalidOperationException("Fact type mismatch.");
        return JsonSerializer.Deserialize<T>(payload.CopyBytes()) is T value
            ? value : throw new InvalidOperationException("Null fact payload.");
    }
}

internal sealed record CommitRoot(StateRoot State, ImmutableDictionary<WorkId, WorkRecord> Pending,
    long Sequence, long Microstep, ImmutableArray<FactRecord> Facts, SettlementRecord? LastSettlement = null)
{
    internal static CommitRoot Initial(StateRoot state) =>
        new(state, ImmutableDictionary<WorkId, WorkRecord>.Empty, 0, 0, []);

    internal IEnumerable<WorkRecord> OrderedWork() => Pending.Values
        .OrderBy(work => work.At).ThenBy(work => work.Microstep).ThenBy(work => work.Id.Sequence);
}

// Data contract shared by Scheduling and Transactions, not a scheduler implementation.
/// <summary>Reasons that coincide at a selected logical boundary.</summary>
[Flags]
public enum BoundaryReason
{
    /// <summary>Caller-requested advance cutoff.</summary>
    Target = 1,
    /// <summary>Known work is due at the boundary.</summary>
    ScheduledWork = 2,
    /// <summary>One or more registered providers predicted this boundary.</summary>
    Prediction = 4,
    /// <summary>Fixed-origin sampling grid boundary.</summary>
    Grid = 8
}

/// <summary>A planned half-open evolution interval followed by boundary coordination.</summary>
/// <param name="Start">Committed initial instant.</param>
/// <param name="End">Proposed ending instant.</param>
/// <param name="Reason">Coincident boundary reasons.</param>
public sealed record BoundaryInterval(LogicalInstant Start, LogicalInstant End, BoundaryReason Reason)
{
    /// <summary>Checked duration of the interval.</summary>
    public TimeSpan Duration => End - Start;
    /// <summary>Whether a model/schedule reason exists beyond the caller cutoff.</summary>
    public bool IsSemantic => (Reason & ~BoundaryReason.Target) != 0;
}

internal sealed record BoundaryAction(Participant Participant, Func<TransactionContext, BoundaryInterval, bool> Handler);
