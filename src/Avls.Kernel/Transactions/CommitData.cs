// Narrow data contracts shared by the commit authority and the message router.
// No dependency on a concrete router or scheduler implementation.
using System.Collections.Immutable;
using System.Text.Json;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;

namespace Avls.Kernel.Transactions;

internal sealed class Participant(RuntimeIdentity runtime, int ordinal, NamespaceId name)
{
    internal RuntimeIdentity Runtime { get; } = runtime;
    internal int Ordinal { get; } = ordinal;
    internal NamespaceId Name { get; } = name;
}

[Flags]
internal enum OperationUse { External = 1, Participant = 2, Deferred = 4 }

internal abstract class OperationKey(Participant target, SymbolName name, OperationUse use, bool rejectIsTerminal)
{
    internal Participant Target { get; } = target;
    internal SymbolName Name { get; } = name;
    internal OperationUse Use { get; } = use;
    internal bool RejectIsTerminal { get; } = rejectIsTerminal;
}

internal sealed class OperationKey<T>(Participant target, SymbolName name, OperationUse use,
    Func<T, byte[]> encode, Func<byte[], T> decode, bool rejectIsTerminal) : OperationKey(target, name, use, rejectIsTerminal)
{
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

internal sealed class QueryKey<TRequest, TResult>(Participant target, SymbolName name, bool external)
{
    internal Participant Target { get; } = target;
    internal SymbolName Name { get; } = name;
    internal bool External { get; } = external;
}

internal interface IMessageDispatch
{
    bool Contains(OperationKey? key);
    bool Dispatch(OperationKey key, FrozenPayload payload, TransactionContext context);
    bool ContainsQuery<TRequest, TResult>(QueryKey<TRequest, TResult>? key);
    TResult Query<TRequest, TResult>(QueryKey<TRequest, TResult> key, TRequest request, IStateReader view);
}

internal readonly record struct WorkId(RuntimeIdentity? Scope, long Sequence);

internal sealed record WorkRecord(WorkId Id, OperationKey Operation, FrozenPayload Payload,
    LogicalInstant At, long Microstep, WorkId? Cause, Participant? Issuer,
    ImmutableArray<StateVersionToken> Preconditions = default);

internal sealed record SettlementRecord(WorkId Work, TransactionOutcome Outcome, string Reason,
    LogicalInstant At, Revision Revision, WorkId? Cause);

internal sealed class FactRecord(SymbolName name, Type payloadType, FrozenPayload payload)
{
    internal SymbolName Name { get; } = name;

    internal static FactRecord Json<T>(SymbolName name, T value)
    {
        if (!name.IsValid) throw new ArgumentException("Invalid fact name.", nameof(name));
        ArgumentNullException.ThrowIfNull(value);
        var record = new FactRecord(name, typeof(T), new FrozenPayload(JsonSerializer.SerializeToUtf8Bytes(value)));
        _ = record.Read<T>();
        return record;
    }

    internal T Read<T>()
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
[Flags]
internal enum BoundaryReason { Target = 1, ScheduledWork = 2, Prediction = 4, Grid = 8 }

internal sealed record BoundaryInterval(LogicalInstant Start, LogicalInstant End, BoundaryReason Reason)
{
    internal TimeSpan Duration => End - Start;
    internal bool IsSemantic => (Reason & ~BoundaryReason.Target) != 0;
}

internal sealed record BoundaryAction(Participant Participant, Func<TransactionContext, BoundaryInterval, bool> Handler);
