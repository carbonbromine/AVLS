// Static registered operation routing. No queue, thread or separate commit authority.
using System.Text.Json;
using Avls.Kernel.Primitives;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Messaging;

internal sealed class MessageRouter : IMessageDispatch
{
    private readonly Dictionary<OperationKey, Func<TransactionContext, FrozenPayload, bool>> _handlers = [];
    private readonly HashSet<(Participant, SymbolName)> _addresses = [];
    private bool _sealed;

    internal OperationKey<T> Register<T>(Participant target, SymbolName name, OperationUse use,
        Func<TransactionContext, T, bool> handler, Func<T, byte[]> encode, Func<byte[], T> decode)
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
        var key = new OperationKey<T>(target, name, use, encode, decode);
        _handlers.Add(key, (context, payload) => handler(context, key.Materialize(payload)));
        return key;
    }

    internal OperationKey<T> RegisterJson<T>(Participant target, SymbolName name, OperationUse use,
        Func<TransactionContext, T, bool> handler) =>
        Register(target, name, use, handler, value => JsonSerializer.SerializeToUtf8Bytes(value),
            bytes => JsonSerializer.Deserialize<T>(bytes)
                is T value ? value : throw new InvalidOperationException("Null payload."));

    internal void Seal() => _sealed = true;

    public bool Contains(OperationKey? key) => key is not null && _handlers.ContainsKey(key);

    public bool Dispatch(OperationKey key, FrozenPayload payload, TransactionContext context)
    {
        if (!_sealed || !_handlers.TryGetValue(key, out var handler))
            throw new InvalidOperationException("Unknown or unsealed operation.");
        return handler(context, payload);
    }
}
