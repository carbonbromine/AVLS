// ============================================================================
// 模块分层：Framework - State
// 文件职责：以当前执行帧或只读视图为唯一身份来源，所有访问委托给受限内核作用域。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;

namespace Avls.Framework;

/// <summary>按作用域取得解码副本，修改对象不产生隐式写入。</summary>
/// <remarks>每次操作先检查原始作用域的线程与寿命。未获授权的状态与未知状态均不出现在目录。</remarks>
public class ReadStates
{
    private protected readonly Bindings Table;
    private protected readonly string Id;
    private readonly Func<StateHandle, EncodedValue> _read;
    private readonly Func<StateHandle, bool> _canRead;
    private readonly Func<LogicalInstant> _now;
    private readonly Action<string> _fail;

    internal ReadStates(Bindings table, string id, Func<StateHandle, EncodedValue> read,
        Func<StateHandle, bool> canRead, Func<LogicalInstant> now, Action<string> fail)
    {
        Table = table;
        Id = id;
        _read = read;
        _canRead = canRead;
        _now = now;
        _fail = fail;
    }

    internal LogicalInstant Instant => _now();

    private protected (StateHandle Handle, ContractCodec<T> Codec) Resolve<T>(string name, StateRef<T>? symbol = null)
    {
        _ = Instant;
        var state = Table.State(Bindings.Full(Id, name));
        if (state is null || !_canRead(state.Handle) || state.Symbol is not StateRef<T> bound ||
            (symbol is not null && !ReferenceEquals(bound, symbol)))
        {
            _fail("状态不可访问。");
            throw new InvalidOperationException("状态不可访问。");
        }
        return (state.Handle, bound.Codec);
    }

    // 仅包围适配器的编解码，不吞掉内核对公开能力的正常前置拒绝。
    // 业务代码即便捕获错误，状态、嵌套结果与待处理工作也不能部分提交。
    internal T ConvertValue<T>(Func<T> convert)
    {
        _ = Instant;
        try { return convert(); }
        catch (Exception)
        {
            _fail("业务契约编解码失败。");
            throw;
        }
    }

    /// <summary>仅投影当前所有者有权读取的状态。</summary>
    /// <returns>经内核逐槽授权的描述副本，不包含原始值。</returns>
    public IReadOnlyList<StateContract> Discover()
    {
        _ = Instant;
        return Table.States.Where(s => _canRead(s.Handle)).Select(s => s.Contract).ToArray();
    }

    /// <summary>按本地符号读取独立副本。</summary>
    /// <typeparam name="T">声明的状态类型。</typeparam>
    /// <param name="state">当前插件声明的符号。</param>
    /// <returns>已解码的当前值。</returns>
    public T Get<T>(StateRef<T> state)
    {
        var slot = Resolve(state.Name, state);
        var bytes = _read(slot.Handle);
        return ConvertValue(() => slot.Codec.Decode(bytes));
    }

    /// <summary>读取已获授权的本地或共享状态。</summary>
    /// <typeparam name="T">提供方的精确状态类型。</typeparam>
    /// <param name="name">本地或全限定名。</param>
    /// <returns>解码副本。</returns>
    /// <exception cref="InvalidOperationException">名称不可用或契约不匹配。</exception>
    public T Get<T>(string name)
    {
        var slot = Resolve<T>(name);
        var bytes = _read(slot.Handle);
        return ConvertValue(() => slot.Codec.Decode(bytes));
    }
}

/// <summary>所有者当前执行帧的写入口，读取旧值始终使用进入根时的基线。</summary>
public sealed class TransactionStates : ReadStates
{
    private readonly TransactionContext _ctx;

    internal TransactionStates(Bindings table, string id, TransactionContext ctx)
        : base(table, id, ctx.Read, ctx.CanRead, () => ctx.Now, ctx.FailProtocol) => _ctx = ctx;

    /// <summary>编码并验证后写入当前草稿。业务捕获编码异常也不能恢复该根。</summary>
    /// <typeparam name="T">符号声明的精确类型。</typeparam>
    /// <param name="state">本插件的局部符号。</param>
    /// <param name="value">本次写入的值。</param>
    public void Set<T>(StateRef<T> state, T value)
    {
        var slot = Resolve(state.Name, state);
        var encoded = ConvertValue(() => slot.Codec.Encode(value));
        _ctx.Write(slot.Handle, encoded);
    }

    /// <summary>读取本地基线，适于演化积分。</summary>
    /// <typeparam name="T">声明类型。</typeparam>
    /// <param name="state">局部符号。</param>
    /// <returns>不包含本根写入的值。</returns>
    public T GetBefore<T>(StateRef<T> state)
    {
        var slot = Resolve(state.Name, state);
        var bytes = _ctx.ReadBefore(slot.Handle);
        return ConvertValue(() => slot.Codec.Decode(bytes));
    }

    /// <summary>读取可见状态的基线。</summary>
    /// <typeparam name="T">共享契约类型。</typeparam>
    /// <param name="name">本地或全限定名。</param>
    /// <returns>本次事务开始时的值。</returns>
    public T GetBefore<T>(string name)
    {
        var slot = Resolve<T>(name);
        var bytes = _ctx.ReadBefore(slot.Handle);
        return ConvertValue(() => slot.Codec.Decode(bytes));
    }
}

/// <summary>可用性、预测、约束和模型参数的只读作用域。</summary>
/// <remarks>只在回调的原线程有效，不暴露内核视图、应用或租约。</remarks>
public class PluginReadContext
{
    private readonly string _caller;
    internal Bindings Table { get; }
    internal string Id { get; }

    internal PluginReadContext(Bindings table, string id, IReadOnlyStateView view, CallerPrincipal caller = default)
        : this(table, id, new ReadStates(table, id, view.Read, view.CanRead, () => view.Now, view.FailProtocol), caller) { }

    internal PluginReadContext(Bindings table, string id, ReadStates states, CallerPrincipal caller)
    {
        Table = table;
        Id = id;
        States = states;
        _caller = Bindings.Identify(caller);
    }

    /// <summary>当前视图的逻辑时刻。</summary>
    public TimeSpan Now => TimeSpan.FromTicks(States.Instant.Ticks);

    /// <summary>直接调用者的注册名，无调用主体时为空。</summary>
    public string Caller { get { _ = Now; return _caller; } }

    /// <summary>受当前所有者读权限限制的入口。</summary>
    public ReadStates States { get; }
}

/// <summary>一等查询的作用域，只能读取和继续发起授权查询。</summary>
public class PluginQueryContext : PluginReadContext
{
    // 当前帧只能来自下列两种上下文之一。直接引用活动视图，避免为每次演化分配查询和取版本的委托。
    // 前置失败也使用同一活动帧的版本，禁止临时改读全局快照。
    private readonly QueryContext? _query;
    private readonly TransactionContext? _transaction;

    internal PluginQueryContext(Bindings table, string id, QueryContext ctx)
        : base(table, id, ctx, ctx.Caller)
    {
        _query = ctx;
    }

    internal PluginQueryContext(Bindings table, string id, TransactionContext ctx)
        : base(table, id, new TransactionStates(table, id, ctx), ctx.Caller)
    {
        _transaction = ctx;
    }

    /// <summary>在当前读视图尝试查询，可选依赖缺失或动态不可用时允许调用者继续。</summary>
    /// <remarks>
    /// 只有显式声明为可选且缺失的依赖才返回缺失状态。其他未知名称、返回类型不匹配与无权访问统一隐藏为未授权。
    /// 查询回调或解码故障仍使所属查询失败或当前事务投毒，捕获异常无法将其降级成可选失败。
    /// </remarks>
    /// <typeparam name="T">目标查询绑定的真实返回类型。</typeparam>
    /// <param name="name">本地或全限定查询名。</param>
    /// <param name="args">按目标契约验证的参数对象，省略时传入空对象。</param>
    /// <returns>当前视图的受限回执，只有成功时带结果。事务中的返回值随根结算。</returns>
    /// <exception cref="InvalidOperationException">视图失效、跨线程、编解码失败或内部查询协议故障。</exception>
    public CallResult<T> TryQuery<T>(string name, object? args = null)
    {
        // 1. 先访问活动视图，再解析声明。未知目标也不能通过缓存的目录绕过回调作用域。
        var now = Now;
        var op = Table.Find(Bindings.Full(Id, name), true);
        if (op?.Query is not { } handle || op.ResultType != typeof(T))
            return new(Table.IsMissing(Id, name) ? CallStatus.NotAvailable : CallStatus.Unauthorized,
                (_query?.Revision ?? _transaction!.PendingRevision).Value, now);

        // 2. 底层以当前帧所有者授权。已发生的协议错误由查询或会话记录，不向业务提供降级分支。
        var bytes = States.ConvertValue(() => ContractJson.EncodeArguments(args));
        var receipt = _query is null ? _transaction!.Query(handle, bytes) : _query.Query(handle, bytes);
        if (receipt.Status == QueryStatus.Faulted)
            throw new InvalidOperationException("查询处理器违反协议。");
        if (receipt.HasResult)
            return new(CallStatus.Succeeded, receipt.Revision.Value, now, true,
                States.ConvertValue(() => op.DecodeAs<T>(receipt.Result!)));
        return new(receipt.Status switch
        {
            QueryStatus.NotAvailable => CallStatus.NotAvailable,
            QueryStatus.InvalidInput => CallStatus.InvalidInput,
            _ => CallStatus.Unauthorized
        }, receipt.Revision.Value, now);
    }

    /// <summary>从当前视图执行同步只读查询。</summary>
    /// <typeparam name="T">查询声明的返回类型。</typeparam>
    /// <param name="name">本地或全限定查询名。</param>
    /// <param name="args">参数对象，省略时使用空对象。</param>
    /// <returns>查询结果副本。</returns>
    /// <exception cref="InvalidOperationException">只读查询不可用、被拒绝、协议失败或结果类型不匹配。</exception>
    public T Query<T>(string name, object? args = null)
    {
        var receipt = TryQuery<T>(name, args);
        return receipt.HasResult ? receipt.Result! : throw new InvalidOperationException("查询不可用。");
    }
}

/// <summary>仅在当前事务执行帧有效的同步能力。嵌套结果随外层整根回滚。</summary>
/// <remarks>禁止跨线程持有、等待外部请求或传递自选调用主体。</remarks>
public sealed partial class PluginTransactionContext : PluginQueryContext
{
    private readonly TransactionContext _ctx;
    internal PluginTransactionContext(Bindings table, string id, TransactionContext ctx) : base(table, id, ctx) => _ctx = ctx;

    /// <summary>当前帧的读写入口。</summary>
    public new TransactionStates States => (TransactionStates)base.States;
    /// <summary>根事务开始时的逻辑时刻。</summary>
    public TimeSpan BeforeNow => TimeSpan.FromTicks(_ctx.BeforeNow.Ticks);
    /// <summary>发起本根的原始主体，跨帧不改变。</summary>
    public string Origin => Bindings.Identify(_ctx.Origin);
    /// <summary>当前执行插件的注册名。</summary>
    public string Owner => _ctx.Owner.Name.Value;

    /// <summary>显式拒绝整根，即使父帧捕获异常也不能提交草稿。</summary>
    /// <param name="code">可公开的业务码。</param>
    /// <param name="message">业务拒绝原因，仅供可信端诊断。</param>
    public void Reject(string code, string message) => _ctx.Reject(code, message);

    /// <summary>在草稿视图发现当前可用的公开能力。</summary>
    /// <param name="mode">所需模式，默认全部。</param>
    /// <returns>已过滤的契约列表。</returns>
    public IReadOnlyList<CapabilityContract> Discover(Access mode = Access.None) =>
        Table.Project(_ctx.Discover((CapabilityAccessModes)mode));

    /// <summary>同步调用并保留公开前置失败的状态。</summary>
    /// <typeparam name="T">所需结果类型。</typeparam>
    /// <param name="name">本地或全限定名。</param>
    /// <param name="args">参数对象。</param>
    /// <returns>成功结果只在本根内暂定。</returns>
    public CallResult<T> TryInvoke<T>(string name, object? args = null) => InvokeCore<T>(name, args, null);

    private CallResult<T> InvokeCore<T>(string name, object? args, string? version)
    {
        var now = Now;
        var revision = _ctx.PendingRevision.Value;
        var op = Table.Find(Bindings.Full(Id, name), false, version);
        if (op?.Transaction is not { } handle || op.ResultType != typeof(T))
            return new(Table.IsMissing(Id, name) ? CallStatus.NotAvailable : CallStatus.Unauthorized, revision, now);

        var receipt = _ctx.Invoke(handle, States.ConvertValue(() => ContractJson.EncodeArguments(args)));
        return receipt.HasResult
            ? new(CallStatus.Succeeded, revision, now, true, States.ConvertValue(() => op.DecodeAs<T>(receipt.Result!)))
            : new(receipt.Status switch
            {
                InvokeStatus.InvalidInput => CallStatus.InvalidInput,
                InvokeStatus.NotAvailable => CallStatus.NotAvailable,
                _ => CallStatus.Unauthorized
            }, revision, now);
    }

    private T Required<T>(CallResult<T> receipt)
    {
        if (!receipt.HasResult) Reject($"INVOKE_{receipt.Status.ToString().ToUpperInvariant()}", "必要调用未成功。");
        return receipt.Result!;
    }

    /// <summary>执行必要的同步嵌套调用，前置失败自动拒绝根。</summary>
    /// <typeparam name="T">结果契约。</typeparam>
    /// <param name="name">本地或全限定名。</param>
    /// <param name="args">参数对象。</param>
    /// <returns>暂定结果。</returns>
    public T Invoke<T>(string name, object? args = null) => Required(TryInvoke<T>(name, args));

    /// <summary>按版本化符号调用，复用名称入口的验证与授权。</summary>
    /// <typeparam name="TArgs">参数类型。</typeparam>
    /// <typeparam name="TResult">结果类型。</typeparam>
    /// <param name="symbol">目标及要求版本。</param>
    /// <param name="args">入参。</param>
    /// <returns>暂定结果。</returns>
    public TResult Invoke<TArgs, TResult>(CapabilityRef<TArgs, TResult> symbol, TArgs args) =>
        Required(InvokeCore<TResult>(symbol.Name, args, symbol.Version));

    /// <summary>执行没有业务返回值的必要嵌套动作。</summary>
    /// <param name="name">目标名。</param>
    /// <param name="args">参数对象。</param>
    public void Invoke(string name, object? args = null) => Invoke<VoidResult>(name, args);

    /// <summary>将一次动作写入当前草稿的工作索引。</summary>
    /// <param name="name">目标名。</param>
    /// <param name="at">不早于当前时刻的逻辑时间。</param>
    /// <param name="args">立即编码的入参。</param>
    /// <returns>永不复用的工作序号，外层回滚后无效。</returns>
    public long Schedule(string name, TimeSpan at, object? args = null) => ScheduleWork(name, at, args).Serial;
}
