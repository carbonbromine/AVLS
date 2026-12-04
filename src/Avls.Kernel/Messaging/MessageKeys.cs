// ============================================================================
// 模块分层：Layer 1 - Messaging（Avls.Kernel.Messaging）
// 文件职责：定义绑定到运行实例作用域的强类型消息句柄（QueryKey、CommandKey、
//           ParticipantOperation、FactKey），封装注册索引、窄令牌与值隔离器引用。
//           上述句柄不标注 [KernelProvenImmutable]；需存入权威状态时请使用 OperationToken。
// ============================================================================

using System.Globalization;
using System.Runtime.CompilerServices;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Messaging;

/// <summary>
/// 表示绑定到特定运行实例的强类型只读查询句柄。
/// </summary>
/// <typeparam name="TRequest">查询请求的准确 CLR 类型。</typeparam>
/// <typeparam name="TResult">查询结果的准确 CLR 类型。</typeparam>
/// <remarks>
/// <para>
/// <see cref="QueryKey{TRequest, TResult}"/> 仅由运行时装配入口在配置冻结前签发，外部代码无法伪造。
/// 句柄内部持有请求与结果的强类型值隔离器引用，因此刻意不标注 <c>[KernelProvenImmutable]</c>，不可直接存入 Direct 状态槽位。
/// </para>
/// <para>
/// 等价性严格校验所属运行实例的私有作用域引用与注册索引；未初始化默认值（<c>default</c>）及跨运行实例句柄在所有内核入口中均会被拒绝。
/// </para>
/// </remarks>
public readonly record struct QueryKey<TRequest, TResult>
{
    /// <summary>所属运行实例的不可伪造引用令牌；<see langword="null"/> 表示未初始化默认值。</summary>
    internal readonly RuntimeScopeToken? Scope;

    /// <summary>在所属 <see cref="MessageRouter"/> 冻结查询表中的稠密注册索引（有效时 &gt;= 0）。</summary>
    internal readonly int RegistrationIndex;

    /// <summary>绑定到该查询请求的强类型值隔离器，供事务扩展方法在跨边界前冻结请求。</summary>
    internal readonly ValueSlotIsolation<TRequest>? RequestIsolation;

    /// <summary>绑定到该查询结果的强类型值隔离器，供事务扩展方法在返回前物化结果。</summary>
    internal readonly ValueSlotIsolation<TResult>? ResultIsolation;

    /// <summary>
    /// 由装配器在冻结前签发强类型查询句柄。
    /// </summary>
    /// <param name="scope">所属运行实例作用域令牌。</param>
    /// <param name="registrationIndex">非负稠密注册索引。</param>
    /// <param name="ns">已校验有效的命名空间名称。</param>
    /// <param name="name">已校验有效的查询符号名。</param>
    /// <param name="requestIsolation">非空的请求值隔离器。</param>
    /// <param name="resultIsolation">非空的结果值隔离器。</param>
    internal QueryKey(
        RuntimeScopeToken scope,
        int registrationIndex,
        NamespaceId ns,
        SymbolName name,
        ValueSlotIsolation<TRequest> requestIsolation,
        ValueSlotIsolation<TResult> resultIsolation)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentOutOfRangeException.ThrowIfNegative(registrationIndex);
        if (!ns.IsValid)
        {
            throw new ArgumentException("QueryKey requires a valid NamespaceId.", nameof(ns));
        }

        if (!name.IsValid)
        {
            throw new ArgumentException("QueryKey requires a valid SymbolName.", nameof(name));
        }

        ArgumentNullException.ThrowIfNull(requestIsolation);
        ArgumentNullException.ThrowIfNull(resultIsolation);

        Scope = scope;
        RegistrationIndex = registrationIndex;
        Namespace = ns;
        Name = name;
        RequestIsolation = requestIsolation;
        ResultIsolation = resultIsolation;
        RequestStorageMode = requestIsolation.Mode;
        ResultStorageMode = resultIsolation.Mode;
    }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化默认值返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Scope?.Id ?? default;

    /// <summary>
    /// 获取查询所属的命名空间名称（仅作分组与诊断标识）。
    /// </summary>
    public NamespaceId Namespace { get; }

    /// <summary>
    /// 获取查询的局部符号名。
    /// </summary>
    public SymbolName Name { get; }

    /// <summary>
    /// 获取查询请求参数采用的值隔离存储路径。
    /// </summary>
    public ValueStorageMode RequestStorageMode { get; }

    /// <summary>
    /// 获取查询返回值采用的值隔离存储路径。
    /// </summary>
    public ValueStorageMode ResultStorageMode { get; }

    /// <summary>
    /// 获取一个值，指示当前查询句柄是否由有效运行实例签发。
    /// </summary>
    public bool IsValid =>
        Scope is not null
        && RegistrationIndex >= 0
        && RequestIsolation is not null
        && ResultIsolation is not null;

    /// <summary>
    /// 判断当前查询句柄是否有效且属于指定运行实例作用域。
    /// </summary>
    /// <param name="scope">目标运行实例作用域令牌。</param>
    /// <returns>若有效且引用令牌一致则返回 <see langword="true"/>。</returns>
    internal bool BelongsTo(RuntimeScopeToken scope) => IsValid && ReferenceEquals(Scope, scope);

    /// <summary>
    /// 按运行实例作用域引用与稠密注册索引判断两个查询句柄是否相等。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="QueryKey{TRequest, TResult}"/>。</param>
    /// <returns>同为未初始化或来自同一运行实例且注册索引一致时返回 <see langword="true"/>。</returns>
    public bool Equals(QueryKey<TRequest, TResult> other) =>
        ReferenceEquals(Scope, other.Scope)
        && RegistrationIndex == other.RegistrationIndex
        && IsValid == other.IsValid;

    /// <summary>
    /// 返回与 <see cref="Equals(QueryKey{TRequest, TResult})"/> 一致的哈希码。
    /// </summary>
    /// <returns>当前查询句柄的哈希码。</returns>
    public override int GetHashCode() =>
        !IsValid ? 0 : HashCode.Combine(RuntimeHelpers.GetHashCode(Scope!), RegistrationIndex);

    /// <summary>
    /// 返回可读的诊断表示文本，不作为序列化或权限凭据格式。
    /// </summary>
    /// <returns>包含请求/结果类型名、命名空间、符号名与索引的诊断字符串。</returns>
    public override string ToString() =>
        IsValid
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"query<{typeof(TRequest).Name},{typeof(TResult).Name}>:{Namespace}/{Name}[{RegistrationIndex}]")
            : $"<uninitialized-query-key<{typeof(TRequest).Name},{typeof(TResult).Name}>>";
}

/// <summary>
/// 表示绑定到特定运行实例与目标参与者的强类型命令句柄。
/// </summary>
/// <typeparam name="TPayload">命令载荷的准确 CLR 类型。</typeparam>
/// <remarks>
/// <para>
/// <see cref="CommandKey{TPayload}"/> 仅由运行时装配入口签发；持有句柄本身并不绕过外部提交开关或内部延迟授权白名单。
/// 句柄内部封装了 <see cref="ValueSlotIsolation{T}"/>（可能持有用户提供的 <see cref="IValueCodec{T}"/>），
/// 因此刻意不标注 <c>[KernelProvenImmutable]</c>；若需在 Direct 状态中持久化引用命令身份，请改存 <see cref="Token"/>。
/// </para>
/// </remarks>
public readonly record struct CommandKey<TPayload>
{
    /// <summary>所属运行实例的不可伪造引用令牌；<see langword="null"/> 表示未初始化默认值。</summary>
    internal readonly RuntimeScopeToken? Scope;

    /// <summary>绑定到该命令载荷的强类型值隔离器，用于在提交或暂存前冻结载荷。</summary>
    internal readonly ValueSlotIsolation<TPayload>? PayloadIsolation;

    /// <summary>
    /// 由装配器在冻结前签发强类型命令句柄。
    /// </summary>
    /// <param name="scope">所属运行实例作用域令牌。</param>
    /// <param name="token">归属于 <paramref name="scope"/> 的非泛型操作令牌。</param>
    /// <param name="payloadIsolation">非空的载荷值隔离器。</param>
    /// <param name="allowExternalSubmission">是否允许经由外部提交入口接纳该命令。</param>
    /// <param name="defaultRejectionDisposition">命令正常拒绝时的默认处置策略。</param>
    /// <param name="allowManualExecutionWhenBlocked">当同时间边界存在阻塞项时，是否允许人工显式执行该命令。</param>
    internal CommandKey(
        RuntimeScopeToken scope,
        OperationToken token,
        ValueSlotIsolation<TPayload> payloadIsolation,
        bool allowExternalSubmission,
        CommandRejectionDisposition defaultRejectionDisposition,
        bool allowManualExecutionWhenBlocked)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(payloadIsolation);
        if (!token.BelongsTo(scope))
        {
            throw new ArgumentException("CommandKey requires a valid OperationToken belonging to the same runtime scope.", nameof(token));
        }

        Scope = scope;
        Token = token;
        PayloadIsolation = payloadIsolation;
        PayloadStorageMode = payloadIsolation.Mode;
        AllowExternalSubmission = allowExternalSubmission;
        DefaultRejectionDisposition = defaultRejectionDisposition;
        AllowManualExecutionWhenBlocked = allowManualExecutionWhenBlocked;
    }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化默认值返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Scope?.Id ?? default;

    /// <summary>
    /// 获取该命令对应的深度不可变非泛型窄操作令牌。
    /// </summary>
    public OperationToken Token { get; }

    /// <summary>
    /// 获取命令所属的命名空间名称。
    /// </summary>
    public NamespaceId Namespace => Token.Namespace;

    /// <summary>
    /// 获取命令的局部符号名。
    /// </summary>
    public SymbolName Name => Token.Name;

    /// <summary>
    /// 获取负责执行该命令的目标参与者句柄。
    /// </summary>
    public ParticipantId TargetParticipant => Token.TargetParticipant;

    /// <summary>
    /// 获取命令载荷采用的值隔离存储路径。
    /// </summary>
    public ValueStorageMode PayloadStorageMode { get; }

    /// <summary>
    /// 获取一个值，指示该命令是否允许通过运行时外部入口提交。
    /// </summary>
    public bool AllowExternalSubmission { get; }

    /// <summary>
    /// 获取命令发生正常拒绝且处理器未显式覆盖时的默认处置策略。
    /// </summary>
    public CommandRejectionDisposition DefaultRejectionDisposition { get; }

    /// <summary>
    /// 获取一个值，指示该命令在运行实例存在阻塞工作项期间是否允许通过显式人工恢复路径执行。
    /// </summary>
    public bool AllowManualExecutionWhenBlocked { get; }

    /// <summary>
    /// 获取一个值，指示当前命令句柄是否由有效运行实例签发。
    /// </summary>
    public bool IsValid => Scope is not null && Token.BelongsTo(Scope) && PayloadIsolation is not null;

    /// <summary>
    /// 判断当前命令句柄是否有效且属于指定运行实例作用域。
    /// </summary>
    /// <param name="scope">目标运行实例作用域令牌。</param>
    /// <returns>若有效且引用令牌一致则返回 <see langword="true"/>。</returns>
    internal bool BelongsTo(RuntimeScopeToken scope) => IsValid && ReferenceEquals(Scope, scope);

    /// <summary>
    /// 按运行实例作用域引用与操作令牌判断两个命令句柄是否相等。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="CommandKey{TPayload}"/>。</param>
    /// <returns>同为未初始化或来自同一运行实例且令牌一致时返回 <see langword="true"/>。</returns>
    public bool Equals(CommandKey<TPayload> other) =>
        ReferenceEquals(Scope, other.Scope)
        && Token.Equals(other.Token)
        && IsValid == other.IsValid;

    /// <summary>
    /// 返回与 <see cref="Equals(CommandKey{TPayload})"/> 一致的哈希码。
    /// </summary>
    /// <returns>当前命令句柄的哈希码。</returns>
    public override int GetHashCode() =>
        !IsValid ? 0 : HashCode.Combine(RuntimeHelpers.GetHashCode(Scope!), Token.RegistrationIndex);

    /// <summary>
    /// 返回可读的诊断表示文本，不作为序列化或权限凭据格式。
    /// </summary>
    /// <returns>包含载荷类型名、命名空间、符号名与目标参与者序号的诊断字符串。</returns>
    public override string ToString() =>
        IsValid
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"cmd<{typeof(TPayload).Name}>:{Namespace}/{Name}@{TargetParticipant.Token}")
            : $"<uninitialized-command-key<{typeof(TPayload).Name}>>";
}

/// <summary>
/// 表示绑定到特定运行实例与目标参与者的强类型同步参与者操作句柄（对应 R04）。
/// </summary>
/// <typeparam name="TRequest">同步调用请求参数的准确 CLR 类型。</typeparam>
/// <typeparam name="TResult">同步调用暂存返回值的准确 CLR 类型。</typeparam>
/// <remarks>
/// <para>
/// 该句柄用于在同一顶层事务内通过 <see cref="TransactionMessagingExtensions.Invoke{TRequest, TResult}"/> 或
/// <see cref="TransactionMessagingExtensions.TryInvokeCandidate{TRequest, TResult}"/> 同步协作调用目标参与者。
/// 实际调用仍受 <see cref="MessageRouter"/> 中冻结的显式调用方白名单校验约束。
/// </para>
/// <para>
/// 因内部封装值隔离器与可选结果编解码器引用，本类型不标注 <c>[KernelProvenImmutable]</c>；
/// 若需在权威状态中存储操作身份，请改用 <see cref="Token"/>。
/// </para>
/// </remarks>
public readonly record struct ParticipantOperation<TRequest, TResult>
{
    /// <summary>所属运行实例的不可伪造引用令牌；<see langword="null"/> 表示未初始化默认值。</summary>
    internal readonly RuntimeScopeToken? Scope;

    /// <summary>绑定到同步请求参数的强类型值隔离器。</summary>
    internal readonly ValueSlotIsolation<TRequest>? RequestIsolation;

    /// <summary>绑定到暂存返回值的强类型值隔离器。</summary>
    internal readonly ValueSlotIsolation<TResult>? ResultIsolation;

    /// <summary>当返回值采用 <see cref="ValueStorageMode.Codec"/> 隔离时持有的编解码器，用于透传给候选试探接口。</summary>
    internal readonly IValueCodec<TResult>? ResultCodec;

    /// <summary>
    /// 由装配器在冻结前签发强类型参与者操作句柄。
    /// </summary>
    /// <param name="scope">所属运行实例作用域令牌。</param>
    /// <param name="token">归属于 <paramref name="scope"/> 的非泛型操作令牌。</param>
    /// <param name="requestIsolation">非空的请求值隔离器。</param>
    /// <param name="resultIsolation">非空的返回值隔离器。</param>
    /// <param name="resultCodec">当 <paramref name="resultIsolation"/> 使用 <see cref="ValueStorageMode.Codec"/> 时必须提供的结果编解码器；Direct 路径传 <see langword="null"/>。</param>
    internal ParticipantOperation(
        RuntimeScopeToken scope,
        OperationToken token,
        ValueSlotIsolation<TRequest> requestIsolation,
        ValueSlotIsolation<TResult> resultIsolation,
        IValueCodec<TResult>? resultCodec = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(requestIsolation);
        ArgumentNullException.ThrowIfNull(resultIsolation);
        if (!token.BelongsTo(scope))
        {
            throw new ArgumentException("ParticipantOperation requires a valid OperationToken belonging to the same runtime scope.", nameof(token));
        }

        if (resultIsolation.Mode == ValueStorageMode.Codec && resultCodec is null)
        {
            throw new ArgumentNullException(
                nameof(resultCodec),
                "Codec-isolated participant operation result requires a non-null resultCodec for TryInvokeCandidate support.");
        }

        Scope = scope;
        Token = token;
        RequestIsolation = requestIsolation;
        ResultIsolation = resultIsolation;
        ResultCodec = resultCodec;
        RequestStorageMode = requestIsolation.Mode;
        ResultStorageMode = resultIsolation.Mode;
    }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化默认值返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Scope?.Id ?? default;

    /// <summary>
    /// 获取该操作对应的深度不可变非泛型窄操作令牌。
    /// </summary>
    public OperationToken Token { get; }

    /// <summary>
    /// 获取操作所属的命名空间名称。
    /// </summary>
    public NamespaceId Namespace => Token.Namespace;

    /// <summary>
    /// 获取操作的局部符号名。
    /// </summary>
    public SymbolName Name => Token.Name;

    /// <summary>
    /// 获取负责执行该操作的目标参与者句柄。
    /// </summary>
    public ParticipantId TargetParticipant => Token.TargetParticipant;

    /// <summary>
    /// 获取同步请求参数采用的值隔离存储路径。
    /// </summary>
    public ValueStorageMode RequestStorageMode { get; }

    /// <summary>
    /// 获取暂存返回值采用的值隔离存储路径。
    /// </summary>
    public ValueStorageMode ResultStorageMode { get; }

    /// <summary>
    /// 获取一个值，指示当前参与者操作句柄是否由有效运行实例签发。
    /// </summary>
    public bool IsValid =>
        Scope is not null
        && Token.BelongsTo(Scope)
        && RequestIsolation is not null
        && ResultIsolation is not null;

    /// <summary>
    /// 判断当前参与者操作句柄是否有效且属于指定运行实例作用域。
    /// </summary>
    /// <param name="scope">目标运行实例作用域令牌。</param>
    /// <returns>若有效且引用令牌一致则返回 <see langword="true"/>。</returns>
    internal bool BelongsTo(RuntimeScopeToken scope) => IsValid && ReferenceEquals(Scope, scope);

    /// <summary>
    /// 按运行实例作用域引用与操作令牌判断两个参与者操作句柄是否相等。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="ParticipantOperation{TRequest, TResult}"/>。</param>
    /// <returns>同为未初始化或来自同一运行实例且令牌一致时返回 <see langword="true"/>。</returns>
    public bool Equals(ParticipantOperation<TRequest, TResult> other) =>
        ReferenceEquals(Scope, other.Scope)
        && Token.Equals(other.Token)
        && IsValid == other.IsValid;

    /// <summary>
    /// 返回与 <see cref="Equals(ParticipantOperation{TRequest, TResult})"/> 一致的哈希码。
    /// </summary>
    /// <returns>当前操作句柄的哈希码。</returns>
    public override int GetHashCode() =>
        !IsValid ? 0 : HashCode.Combine(RuntimeHelpers.GetHashCode(Scope!), Token.RegistrationIndex);

    /// <summary>
    /// 返回可读的诊断表示文本，不作为序列化或权限凭据格式。
    /// </summary>
    /// <returns>包含请求/结果类型名、命名空间、符号名与目标参与者序号的诊断字符串。</returns>
    public override string ToString() =>
        IsValid
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"op<{typeof(TRequest).Name},{typeof(TResult).Name}>:{Namespace}/{Name}@{TargetParticipant.Token}")
            : $"<uninitialized-participant-op<{typeof(TRequest).Name},{typeof(TResult).Name}>>";
}

/// <summary>
/// 表示绑定到特定运行实例与唯一授权签发者的强类型事实键句柄。
/// </summary>
/// <typeparam name="TPayload">事实载荷的准确 CLR 类型。</typeparam>
/// <remarks>
/// 事实仅用于记录已发生的不可变领域事件/审计记录，仅允许由注册时绑定的唯一 <see cref="Issuer"/> 在活动事务帧内暂存，
/// 并在顶层提交发布后按确定性坐标随提交记录公开。
/// 因内部封装 <see cref="ValueSlotIsolation{T}"/> 引用，本类型不标注 <c>[KernelProvenImmutable]</c>。
/// </remarks>
public readonly record struct FactKey<TPayload>
{
    /// <summary>所属运行实例的不可伪造引用令牌；<see langword="null"/> 表示未初始化默认值。</summary>
    internal readonly RuntimeScopeToken? Scope;

    /// <summary>在所属 <see cref="MessageRouter"/> 冻结事实表中的稠密注册索引（有效时 &gt;= 0）。</summary>
    internal readonly int RegistrationIndex;

    /// <summary>绑定到该事实载荷的强类型值隔离器，用于在暂存前冻结载荷。</summary>
    internal readonly ValueSlotIsolation<TPayload>? PayloadIsolation;

    /// <summary>
    /// 由装配器在冻结前签发强类型事实键句柄。
    /// </summary>
    /// <param name="scope">所属运行实例作用域令牌。</param>
    /// <param name="registrationIndex">非负稠密注册索引。</param>
    /// <param name="ns">已校验有效的命名空间名称。</param>
    /// <param name="name">已校验有效的事实符号名。</param>
    /// <param name="issuer">归属于 <paramref name="scope"/> 的唯一授权签发参与者。</param>
    /// <param name="payloadIsolation">非空的载荷值隔离器。</param>
    internal FactKey(
        RuntimeScopeToken scope,
        int registrationIndex,
        NamespaceId ns,
        SymbolName name,
        ParticipantId issuer,
        ValueSlotIsolation<TPayload> payloadIsolation)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentOutOfRangeException.ThrowIfNegative(registrationIndex);
        if (!ns.IsValid)
        {
            throw new ArgumentException("FactKey requires a valid NamespaceId.", nameof(ns));
        }

        if (!name.IsValid)
        {
            throw new ArgumentException("FactKey requires a valid SymbolName.", nameof(name));
        }

        if (!issuer.BelongsTo(scope))
        {
            throw new ArgumentException("FactKey requires a valid issuer ParticipantId belonging to the same runtime scope.", nameof(issuer));
        }

        ArgumentNullException.ThrowIfNull(payloadIsolation);

        Scope = scope;
        RegistrationIndex = registrationIndex;
        Namespace = ns;
        Name = name;
        Issuer = issuer;
        PayloadIsolation = payloadIsolation;
        PayloadStorageMode = payloadIsolation.Mode;
    }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化默认值返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Scope?.Id ?? default;

    /// <summary>
    /// 获取事实所属的命名空间名称。
    /// </summary>
    public NamespaceId Namespace { get; }

    /// <summary>
    /// 获取事实的局部符号名。
    /// </summary>
    public SymbolName Name { get; }

    /// <summary>
    /// 获取唯一获授权签发该事实的参与者句柄。
    /// </summary>
    public ParticipantId Issuer { get; }

    /// <summary>
    /// 获取事实载荷采用的值隔离存储路径。
    /// </summary>
    public ValueStorageMode PayloadStorageMode { get; }

    /// <summary>
    /// 获取一个值，指示当前事实键句柄是否由有效运行实例签发。
    /// </summary>
    public bool IsValid =>
        Scope is not null
        && RegistrationIndex >= 0
        && Issuer.BelongsTo(Scope)
        && PayloadIsolation is not null;

    /// <summary>
    /// 判断当前事实键句柄是否有效且属于指定运行实例作用域。
    /// </summary>
    /// <param name="scope">目标运行实例作用域令牌。</param>
    /// <returns>若有效且引用令牌一致则返回 <see langword="true"/>。</returns>
    internal bool BelongsTo(RuntimeScopeToken scope) => IsValid && ReferenceEquals(Scope, scope);

    /// <summary>
    /// 按运行实例作用域引用与稠密注册索引判断两个事实键句柄是否相等。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="FactKey{TPayload}"/>。</param>
    /// <returns>同为未初始化或来自同一运行实例且注册索引一致时返回 <see langword="true"/>。</returns>
    public bool Equals(FactKey<TPayload> other) =>
        ReferenceEquals(Scope, other.Scope)
        && RegistrationIndex == other.RegistrationIndex
        && IsValid == other.IsValid;

    /// <summary>
    /// 返回与 <see cref="Equals(FactKey{TPayload})"/> 一致的哈希码。
    /// </summary>
    /// <returns>当前事实键句柄的哈希码。</returns>
    public override int GetHashCode() =>
        !IsValid ? 0 : HashCode.Combine(RuntimeHelpers.GetHashCode(Scope!), RegistrationIndex);

    /// <summary>
    /// 返回可读的诊断表示文本，不作为序列化或权限凭据格式。
    /// </summary>
    /// <returns>包含载荷类型名、命名空间、符号名、签发者序号与索引的诊断字符串。</returns>
    public override string ToString() =>
        IsValid
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"fact<{typeof(TPayload).Name}>:{Namespace}/{Name}@{Issuer.Token}[{RegistrationIndex}]")
            : $"<uninitialized-fact-key<{typeof(TPayload).Name}>>";
}
