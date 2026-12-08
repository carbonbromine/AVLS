// ============================================================================
// 模块分层：K1 - Runtime.Dispatch（Avls.Kernel.Runtime.Dispatch）
// 文件职责：定义强类型只读查询句柄 QueryHandle<TArgs, TResult>、受控只读执行上下文
//           QueryContext 及内部查询定义 QueryDefinition，保证只读、零提交与双向隔离。
// ============================================================================

using System.Text.Json;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;

namespace Avls.Kernel.Runtime.Dispatch;

/// <summary>
/// 表示绑定到特定运行实例的强类型已注册只读查询句柄。
/// </summary>
/// <typeparam name="TArgs">查询输入参数类型。</typeparam>
/// <typeparam name="TResult">查询返回值类型。</typeparam>
/// <remarks>
/// <see cref="QueryHandle{TArgs, TResult}"/> 仅引用静态只读查询定义，不赋予绕过调用者权限的能力，
/// 也不参与工作安排、预测边界或顶层提交。
/// </remarks>
public readonly record struct QueryHandle<TArgs, TResult>
{
    internal QueryHandle(QueryToken token)
    {
        Token = token;
    }

    internal QueryToken Token { get; }

    /// <summary>获取所属运行实例诊断标识。</summary>
    public RuntimeId RuntimeId => Token.RuntimeId;

    /// <summary>获取拥有该查询定义的所有者身份。</summary>
    public OwnerId Owner => Token.Owner;

    /// <summary>获取查询所属命名空间。</summary>
    public NamespaceId Namespace => Token.Namespace;

    /// <summary>获取查询符号名称。</summary>
    public SymbolName Name => Token.Name;

    /// <summary>获取一个值，指示当前句柄是否已有效绑定且泛型签名完全匹配。</summary>
    public bool IsValid =>
        Token.IsValid &&
        Token.ArgsType == typeof(TArgs) &&
        Token.ResultType == typeof(TResult);

    /// <inheritdoc/>
    public override string ToString() => Token.ToString();
}

/// <summary>
/// 表示单次同步只读查询执行期间的受限上下文，仅暴露授权状态读取能力，禁止写入、调度或重入。
/// </summary>
/// <remarks>
/// 本上下文严格绑定到发起线程与活动作用域；查询回调结束后底层视图立即吊销，
/// 任何逃逸、跨线程访问或越权读取均立即触发违例回调并抛出异常。
/// </remarks>
public sealed class QueryContext
{
    private readonly ScopedReadOnlyStateView _view;

    internal QueryContext(
        OwnerId owner,
        CallerPrincipal caller,
        ScopedReadOnlyStateView view)
    {
        Owner = owner;
        Caller = caller;
        _view = view;
    }

    /// <summary>获取所属运行实例的诊断标识。</summary>
    /// <exception cref="InvalidOperationException">当查询上下文已失效或发生跨线程访问时抛出。</exception>
    public RuntimeId RuntimeId
    {
        get
        {
            _view.EnsureActive();
            return _view.RuntimeId;
        }
    }

    /// <summary>获取拥有本查询定义的领域所有者身份。</summary>
    /// <exception cref="InvalidOperationException">当查询上下文已失效或发生跨线程访问时抛出。</exception>
    public OwnerId Owner { get; }

    /// <summary>获取发起本次查询的真实绑定调用主体。</summary>
    /// <exception cref="InvalidOperationException">当查询上下文已失效或发生跨线程访问时抛出。</exception>
    public CallerPrincipal Caller { get; }

    /// <summary>获取本次查询视图所处的逻辑时刻。</summary>
    /// <exception cref="InvalidOperationException">当查询上下文已失效或发生跨线程访问时抛出。</exception>
    public LogicalInstant Now
    {
        get
        {
            _view.EnsureActive();
            return _view.Now;
        }
    }

    /// <summary>获取本次查询视图所处的提交版本号。</summary>
    /// <exception cref="InvalidOperationException">当查询上下文已失效或发生跨线程访问时抛出。</exception>
    public Revision Revision
    {
        get
        {
            _view.EnsureActive();
            return _view.Revision;
        }
    }

    /// <summary>
    /// 从受限只读状态视图读取指定状态槽位的深度隔离值（以查询提供者所有者身份验证读权）。
    /// </summary>
    /// <typeparam name="T">状态槽位类型。</typeparam>
    /// <param name="key">目标状态键。</param>
    /// <returns>隔离后的状态值。</returns>
    public T Read<T>(StateKey<T> key) => _view.Read(key);

    /// <summary>
    /// 尝试从受限只读状态视图读取指定状态槽位的深度隔离值。
    /// </summary>
    /// <typeparam name="T">状态槽位类型。</typeparam>
    /// <param name="key">目标状态键。</param>
    /// <param name="value">读取成功时输出隔离值。</param>
    /// <returns>槽位存在有效值返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool TryRead<T>(StateKey<T> key, out T value) => _view.TryRead(key, out value);

    /// <summary>
    /// 获取目标状态槽位在当前视图中的最后写入版本号。
    /// </summary>
    /// <typeparam name="T">状态槽位类型。</typeparam>
    /// <param name="key">目标状态键。</param>
    /// <returns>最后写入版本号。</returns>
    public Revision GetLastWriteRevision<T>(StateKey<T> key) => _view.GetLastWriteRevision(key);
}

/// <summary>
/// 擦除泛型后的内部只读查询定义基类，供运行期按 <see cref="QueryToken"/> 或公共导出统一执行。
/// </summary>
internal abstract class QueryDefinition
{
    protected QueryDefinition(QueryToken token)
    {
        Token = token;
    }

    internal QueryToken Token { get; }

    internal abstract bool HasStructuredCodecs { get; }

    /// <summary>校验并解码结构化输入载荷为强类型参数，并立即冻结隔离。</summary>
    internal abstract bool TryDecodeAndFreezeStructuredArgs(
        JsonElement element,
        out object? frozenArgs,
        out string error);

    /// <summary>在受控只读上下文中执行已冻结参数，并编码为隔离后的结构化输出载荷。</summary>
    internal abstract StructuredPayload ExecuteStructured(
        QueryContext context,
        object? frozenArgs);
}

/// <summary>
/// 强类型静态只读查询定义，封装同步只读委托、状态双向隔离器及可选的结构化编解码器。
/// </summary>
internal sealed class QueryDefinition<TArgs, TResult> : QueryDefinition
{
    private readonly Func<QueryContext, TArgs, TResult> _handler;
    private readonly ValueSlotIsolation<TArgs> _argsIsolation;
    private readonly ValueSlotIsolation<TResult> _resultIsolation;
    private IStructuredCodec<TArgs>? _structuredArgsCodec;
    private IStructuredCodec<TResult>? _structuredResultCodec;

    internal QueryDefinition(
        QueryToken token,
        Func<QueryContext, TArgs, TResult> handler,
        ValueSlotIsolation<TArgs> argsIsolation,
        ValueSlotIsolation<TResult> resultIsolation)
        : base(token)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(argsIsolation);
        ArgumentNullException.ThrowIfNull(resultIsolation);

        _handler = handler;
        _argsIsolation = argsIsolation;
        _resultIsolation = resultIsolation;
    }

    internal override bool HasStructuredCodecs =>
        _structuredArgsCodec is not null && _structuredResultCodec is not null;

    internal void AttachStructuredCodecs(
        IStructuredCodec<TArgs> argsCodec,
        IStructuredCodec<TResult> resultCodec)
    {
        ArgumentNullException.ThrowIfNull(argsCodec);
        ArgumentNullException.ThrowIfNull(resultCodec);
        _structuredArgsCodec = argsCodec;
        _structuredResultCodec = resultCodec;
    }

    internal object? FreezeArgs(TArgs args) => _argsIsolation.Freeze(args);

    internal TResult ExecuteTyped(QueryContext context, object? frozenArgs)
    {
        var isolatedArgs = _argsIsolation.Materialize(frozenArgs);
        var rawResult = _handler(context, isolatedArgs);
        var frozenResult = _resultIsolation.Freeze(rawResult);
        return _resultIsolation.Materialize(frozenResult);
    }

    internal override bool TryDecodeAndFreezeStructuredArgs(
        JsonElement element,
        out object? frozenArgs,
        out string error)
    {
        if (_structuredArgsCodec is null)
        {
            frozenArgs = null;
            error = $"Query '{Token}' has no registered structured input codec.";
            return false;
        }

        if (!_structuredArgsCodec.TryDecode(element, out var decoded, out error))
        {
            frozenArgs = null;
            return false;
        }

        try
        {
            frozenArgs = _argsIsolation.Freeze(decoded);
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            frozenArgs = null;
            error = ex.Message;
            return false;
        }
    }

    internal override StructuredPayload ExecuteStructured(QueryContext context, object? frozenArgs)
    {
        if (_structuredResultCodec is null)
        {
            throw new InvalidOperationException($"Query '{Token}' has no registered structured output codec.");
        }

        var isolatedResult = ExecuteTyped(context, frozenArgs);
        return _structuredResultCodec.Encode(isolatedResult);
    }
}
