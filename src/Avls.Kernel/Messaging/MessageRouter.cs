// Static registered operation routing. No queue, thread or separate commit authority.
using System.Text.Json;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Messaging;

internal sealed class MessageRouter : IMessageDispatch
{
    private readonly Dictionary<OperationKey, Func<TransactionContext, FrozenPayload, bool>> _handlers = [];
    private readonly HashSet<(Participant, SymbolName)> _addresses = [];
    private readonly Dictionary<object, Delegate> _queries = [];
    private bool _sealed;

    internal OperationKey<T> Register<T>(Participant target, SymbolName name, OperationUse use,
        Func<TransactionContext, T, bool> handler, Func<T, byte[]> encode, Func<byte[], T> decode, bool rejectIsTerminal = false)
    {
        if (_sealed) throw new InvalidOperationException("Message configuration is frozen.");
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(encode);
        ArgumentNullException.ThrowIfNull(decode);
        if (!name.IsValid) throw new ArgumentException("Invalid operation name.", nameof(name));
        if (use == 0 || (use & ~(OperationUse.External | OperationUse.Participant | OperationUse.Deferred)) != 0)
            throw new ArgumentException("Invalid operation use.", nameof(use));
        if (!_addresses.Add((target, name))) throw new InvalidOperationException("Duplicate operation address.");
        var key = new OperationKey<T>(target, name, use, encode, decode, rejectIsTerminal);
        _handlers.Add(key, (context, payload) => handler(context, key.Materialize(payload)));
        return key;
    }

    internal OperationKey<T> RegisterJson<T>(Participant target, SymbolName name, OperationUse use,
        Func<TransactionContext, T, bool> handler, bool rejectIsTerminal = false) =>
        Register(target, name, use, handler, value => JsonSerializer.SerializeToUtf8Bytes(value),
            bytes => JsonSerializer.Deserialize<T>(bytes)
                is T value ? value : throw new InvalidOperationException("Null payload."), rejectIsTerminal);

    internal QueryKey<TRequest, TResult> RegisterJsonQuery<TRequest, TResult>(Participant target,
        SymbolName name, bool external, Func<IStateReader, TRequest, TResult> handler)
    {
        if (_sealed) throw new InvalidOperationException("Message configuration is frozen.");
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(handler);
        if (!name.IsValid) throw new ArgumentException("Invalid query name.", nameof(name));
        if (!_addresses.Add((target, name))) throw new InvalidOperationException("Duplicate operation address.");
        var key = new QueryKey<TRequest, TResult>(target, name, external);
        _queries.Add(key, handler);
        return key;
    }

    public bool ContainsQuery<TRequest, TResult>(QueryKey<TRequest, TResult>? key) =>
        key is not null && _queries.ContainsKey(key);

    public TResult Query<TRequest, TResult>(QueryKey<TRequest, TResult> key, TRequest request, IStateReader view)
    {
        if (!_sealed || !_queries.TryGetValue(key, out var registered)
            || registered is not Func<IStateReader, TRequest, TResult> handler)
            throw new InvalidOperationException("Unknown query or type mismatch.");
        ArgumentNullException.ThrowIfNull(request);
        var copy = JsonSerializer.Deserialize<TRequest>(JsonSerializer.SerializeToUtf8Bytes(request));
        if (copy is null) throw new InvalidOperationException("Null query payload.");
        var result = handler(view, copy);
        ArgumentNullException.ThrowIfNull(result);
        return JsonSerializer.Deserialize<TResult>(JsonSerializer.SerializeToUtf8Bytes(result))
            is TResult value ? value : throw new InvalidOperationException("Null query result.");
    }

    internal void Seal() => _sealed = true;

    public bool Contains(OperationKey? key) => key is not null && _handlers.ContainsKey(key);

    public bool Dispatch(OperationKey key, FrozenPayload payload, TransactionContext context)
    {
        if (!_sealed || !_handlers.TryGetValue(key, out var handler))
            throw new InvalidOperationException("Unknown or unsealed operation.");
        return handler(context, payload);
    }
}
