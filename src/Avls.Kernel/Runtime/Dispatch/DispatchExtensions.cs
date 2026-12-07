// ============================================================================
// 模块分层：K1 - Runtime.Dispatch（Avls.Kernel.Runtime.Dispatch）
// 文件职责：提供事务上下文上的受控扩展入口：强类型与公共导出 Invoke/Schedule、
//           事务内只读 Query 与当前草稿目录发现，保证调用者身份真实传递与违例投毒。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.Transactions;

namespace Avls.Kernel.Runtime.Dispatch;

/// <summary>
/// 为 <see cref="TransactionContext"/> 提供受控内部联合调用、动态公共导出调用、工作安排、
/// 事务内只读查询及目录发现扩展方法。
/// </summary>
public static class DispatchExtensions
{
    /// <summary>
    /// 在当前顶层事务共享草稿的嵌套执行帧中同步调用另一个已注册事务处理函数。
    /// </summary>
    /// <typeparam name="TArgs">目标事务输入参数类型。</typeparam>
    /// <typeparam name="TResult">目标事务返回值类型。</typeparam>
    /// <param name="context">当前活跃的事务上下文。</param>
    /// <param name="handle">目标事务定义句柄，必须属于同一运行实例且对当前所有者开放 <see cref="TransactionPermissions.InternalInvokable"/> 权限。</param>
    /// <param name="args">传递给目标处理函数的参数，将在入帧前经深度隔离。</param>
    /// <returns>经过深度隔离后物化的目标事务返回值。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="context"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentException">当 <paramref name="handle"/> 未初始化、类型不匹配或属于其他运行实例时抛出（并投毒当前事务）。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前所有者无权调用目标事务或缺少 <see cref="TransactionPermissions.InternalInvokable"/> 入口时抛出（并投毒当前事务）。</exception>
    /// <exception cref="InvalidOperationException">当上下文失效、跨线程访问、超出最大调用深度、可用性谓词违规或隔离失败时抛出（并投毒当前事务）。</exception>
    /// <exception cref="TransactionRejectedException">当跨所有者公共能力不可用或被调用处理函数显式调用 <see cref="TransactionContext.Reject"/> 时抛出。</exception>
    public static TResult Invoke<TArgs, TResult>(
        this TransactionContext context,
        TransactionHandle<TArgs, TResult> handle,
        TArgs args)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ValidateForExtensionCall();

        // 1. 先检查句柄基本合法性与运行作用域，防止伪造或跨实例句柄绕过注册表校验。
        if (!handle.IsValid || !ReferenceEquals(handle.Token.Scope, context.Session.Scope))
        {
            var ex = new ArgumentException(
                $"TransactionHandle '{handle}' is uninitialized or belongs to a different runtime instance.",
                nameof(handle));
            context.Session.Poison(ex);
            throw ex;
        }

        // 2. 以当前活动帧所有者作为真实 Caller 委托统一分派器校验权限、动态可用性并切换执行帧。
        var caller = CallerPrincipal.FromOwner(context.FrameOwner);
        return context.Session.Dispatcher.InvokeInSession<TArgs, TResult>(
            context.Session,
            caller,
            handle.Token,
            args);
    }

    /// <summary>
    /// 在当前事务草稿中尝试通过稳定 <see cref="ExportId"/> 动态调用公共命令导出；
    /// 未找到、未授权、非法结构化参数或动态不可用均返回结构化负回执而不投毒事务。
    /// </summary>
    /// <param name="context">当前活跃的事务上下文。</param>
    /// <param name="exportId">目标公共命令导出标识。</param>
    /// <param name="input">有界结构化输入载荷。</param>
    /// <returns>包含执行状态与隔离结构化返回值的 <see cref="StructuredInvokeReceipt"/>。</returns>
    public static StructuredInvokeReceipt TryInvokeExport(
        this TransactionContext context,
        ExportId exportId,
        StructuredPayload input)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ValidateForExtensionCall();

        var registry = (TransactionRegistry)context.Session.Dispatcher;
        return registry.InvokeExportInSession(
            context.Session,
            CallerPrincipal.FromOwner(context.FrameOwner),
            exportId,
            publicName: null,
            input);
    }

    /// <summary>
    /// 在当前事务草稿中尝试通过全局唯一公共名称动态调用公共命令导出。
    /// </summary>
    /// <param name="context">当前活跃的事务上下文。</param>
    /// <param name="publicName">公共导出名称（精确匹配）。</param>
    /// <param name="input">有界结构化输入载荷。</param>
    /// <returns>包含执行状态与隔离结构化返回值的 <see cref="StructuredInvokeReceipt"/>。</returns>
    public static StructuredInvokeReceipt TryInvokeExport(
        this TransactionContext context,
        string publicName,
        StructuredPayload input)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ValidateForExtensionCall();

        var registry = (TransactionRegistry)context.Session.Dispatcher;
        return registry.InvokeExportInSession(
            context.Session,
            CallerPrincipal.FromOwner(context.FrameOwner),
            exportId: null,
            publicName,
            input);
    }

    /// <summary>
    /// 在当前事务草稿中通过 <see cref="ExportId"/> 动态调用公共命令导出；若未成功则调用 <see cref="TransactionContext.Reject"/> 拒绝整根事务。
    /// </summary>
    /// <param name="context">当前活跃的事务上下文。</param>
    /// <param name="exportId">目标公共命令导出标识。</param>
    /// <param name="input">有界结构化输入载荷。</param>
    /// <returns>经过隔离的结构化返回值。</returns>
    public static StructuredPayload InvokeExport(
        this TransactionContext context,
        ExportId exportId,
        StructuredPayload input)
    {
        var receipt = TryInvokeExport(context, exportId, input);
        if (receipt.Status != ExportInvokeStatus.Succeeded)
        {
            context.Reject(
                $"EXPORT_{receipt.Status.ToString().ToUpperInvariant()}",
                receipt.Diagnostic ?? $"Export invocation failed with status {receipt.Status}.");
        }

        return receipt.Result!;
    }

    /// <summary>
    /// 在当前事务草稿中通过公共名称动态调用公共命令导出；若未成功则拒绝整根事务。
    /// </summary>
    /// <param name="context">当前活跃的事务上下文。</param>
    /// <param name="publicName">公共导出名称。</param>
    /// <param name="input">有界结构化输入载荷。</param>
    /// <returns>经过隔离的结构化返回值。</returns>
    public static StructuredPayload InvokeExport(
        this TransactionContext context,
        string publicName,
        StructuredPayload input)
    {
        var receipt = TryInvokeExport(context, publicName, input);
        if (receipt.Status != ExportInvokeStatus.Succeeded)
        {
            context.Reject(
                $"EXPORT_{receipt.Status.ToString().ToUpperInvariant()}",
                receipt.Diagnostic ?? $"Export invocation failed with status {receipt.Status}.");
        }

        return receipt.Result!;
    }

    /// <summary>
    /// 在当前事务草稿中安排一项未来或当前时刻独立执行的待处理工作；仅在顶层事务成功提交后生效。
    /// </summary>
    /// <typeparam name="TArgs">目标事务输入参数类型。</typeparam>
    /// <typeparam name="TResult">目标事务返回值类型。</typeparam>
    /// <param name="context">当前活跃的事务上下文。</param>
    /// <param name="handle">目标事务定义句柄，必须属于同一运行实例且对当前所有者授权 <see cref="TransactionPermissions.Schedulable"/>。</param>
    /// <param name="args">工作参数载荷，将在暂存时立即冻结隔离。</param>
    /// <param name="dueAt">预定执行逻辑时刻，必须大于或等于当前 <see cref="TransactionContext.Now"/>。</param>
    /// <param name="rejectionPolicyOverride">可选的拒绝策略覆盖（仅允许目标所有者在安排自身事务时指定）。</param>
    /// <returns>分配给本次待处理工作实例且永不复用的 <see cref="WorkId"/>。</returns>
    public static WorkId Schedule<TArgs, TResult>(
        this TransactionContext context,
        TransactionHandle<TArgs, TResult> handle,
        TArgs args,
        LogicalInstant dueAt,
        RejectionPolicy? rejectionPolicyOverride = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ValidateForExtensionCall();

        if (!handle.IsValid || !ReferenceEquals(handle.Token.Scope, context.Session.Scope))
        {
            var ex = new ArgumentException(
                $"TransactionHandle '{handle}' is uninitialized or belongs to a different runtime instance.",
                nameof(handle));
            context.Session.Poison(ex);
            throw ex;
        }

        return context.Session.StageSchedule(
            context.FrameOwner,
            WorkIssuerKind.Owner,
            handle.Token,
            args,
            dueAt,
            rejectionPolicyOverride,
            context.Session.CurrentWorkId);
    }

    /// <summary>
    /// 在当前事务草稿中通过公共导出标识安排一项未来或当前时刻执行的公共工作（同时校验静态授权、输入 Schema 与当前可用性）。
    /// </summary>
    /// <param name="context">当前活跃的事务上下文。</param>
    /// <param name="exportId">目标公共命令导出标识。</param>
    /// <param name="input">有界结构化输入载荷。</param>
    /// <param name="dueAt">预定执行逻辑时刻。</param>
    /// <returns>分配的永不复用 <see cref="WorkId"/>。</returns>
    public static WorkId ScheduleExport(
        this TransactionContext context,
        ExportId exportId,
        StructuredPayload input,
        LogicalInstant dueAt)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ValidateForExtensionCall();

        var registry = (TransactionRegistry)context.Session.Dispatcher;
        var caller = CallerPrincipal.FromOwner(context.FrameOwner);

        if (!registry.TryValidateAndFreezeExportCommandArgs(
                caller,
                exportId,
                publicName: null,
                input,
                CapabilityAccessModes.Schedule,
                out var exportEntry,
                out var definition,
                out var frozenArgs,
                out var failureStatus,
                out var error))
        {
            context.Reject($"SCHEDULE_{failureStatus.ToString().ToUpperInvariant()}", error);
        }

        var availability = registry.Catalog.EvaluateAvailability(
            exportEntry!,
            caller,
            CapabilityAccessModes.Schedule,
            context.Session.Draft.CurrentState,
            context.Session.Draft.Now,
            context.Session.PendingRevision,
            context.Session.CallbackScopeTracker);

        if (availability.IsProtocolViolation)
        {
            var ex = new InvalidOperationException(availability.Diagnostic ?? "Availability predicate protocol violation.");
            context.Session.Poison(ex);
            throw ex;
        }

        if (!availability.IsAvailable)
        {
            context.Reject("CAPABILITY_UNAVAILABLE", $"Export '{exportEntry!.Name}' is currently unavailable for Schedule.");
        }

        return context.Session.StageSchedule(
            context.FrameOwner,
            WorkIssuerKind.Owner,
            definition!.Token,
            args: null,
            dueAt,
            rejectionPolicyOverride: null,
            context.Session.CurrentWorkId,
            isPublicPath: true,
            explicitExportId: exportEntry!.Id,
            preFrozenArgs: frozenArgs,
            encodeStructuredResult: true);
    }

    /// <summary>
    /// 在当前活跃事务草稿（<c>Current</c>）上同步执行强类型只读查询；能读取同事务先前写入且不产生额外提交。
    /// </summary>
    /// <typeparam name="TArgs">查询输入参数类型。</typeparam>
    /// <typeparam name="TResult">查询返回值类型。</typeparam>
    /// <param name="context">当前活跃的事务上下文。</param>
    /// <param name="handle">已注册的强类型查询句柄。</param>
    /// <param name="args">查询输入参数。</param>
    /// <returns>包含状态与隔离返回值的 <see cref="QueryReceipt{TResult}"/>。</returns>
    public static QueryReceipt<TResult> Query<TArgs, TResult>(
        this TransactionContext context,
        QueryHandle<TArgs, TResult> handle,
        TArgs args)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ValidateForExtensionCall();

        var registry = (TransactionRegistry)context.Session.Dispatcher;
        var receipt = registry.ExecuteTypedQueryInView(
            CallerPrincipal.FromOwner(context.FrameOwner),
            handle,
            args,
            context.Session.Draft.CurrentState,
            context.Session.Draft.Now,
            context.Session.PendingRevision,
            context.Session.CallbackScopeTracker,
            out var isProtocolViolation);

        if (isProtocolViolation)
        {
            var ex = new InvalidOperationException(receipt.Diagnostic ?? "In-transaction query protocol violation.");
            context.Session.Poison(ex);
            throw ex;
        }

        return receipt;
    }

    /// <summary>
    /// 在当前活跃事务草稿（<c>Current</c>）上通过公共导出标识执行结构化只读查询。
    /// </summary>
    /// <param name="context">当前活跃的事务上下文。</param>
    /// <param name="exportId">目标公共查询导出标识。</param>
    /// <param name="input">有界结构化输入载荷。</param>
    /// <returns>结构化只读查询回执。</returns>
    public static StructuredQueryReceipt QueryExport(
        this TransactionContext context,
        ExportId exportId,
        StructuredPayload input)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ValidateForExtensionCall();

        var registry = (TransactionRegistry)context.Session.Dispatcher;
        var receipt = registry.ExecuteExportQueryInView(
            CallerPrincipal.FromOwner(context.FrameOwner),
            exportId,
            publicName: null,
            input,
            context.Session.Draft.CurrentState,
            context.Session.Draft.Now,
            context.Session.PendingRevision,
            context.Session.CallbackScopeTracker,
            out var isProtocolViolation);

        if (isProtocolViolation)
        {
            var ex = new InvalidOperationException(receipt.Diagnostic ?? "In-transaction export query protocol violation.");
            context.Session.Poison(ex);
            throw ex;
        }

        return receipt;
    }

    /// <summary>
    /// 在当前活跃事务草稿（<c>Current</c>）上通过公共名称执行结构化只读查询。
    /// </summary>
    /// <param name="context">当前活跃的事务上下文。</param>
    /// <param name="publicName">目标公共查询导出名称。</param>
    /// <param name="input">有界结构化输入载荷。</param>
    /// <returns>结构化只读查询回执。</returns>
    public static StructuredQueryReceipt QueryExport(
        this TransactionContext context,
        string publicName,
        StructuredPayload input)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ValidateForExtensionCall();

        var registry = (TransactionRegistry)context.Session.Dispatcher;
        var receipt = registry.ExecuteExportQueryInView(
            CallerPrincipal.FromOwner(context.FrameOwner),
            exportId: null,
            publicName,
            input,
            context.Session.Draft.CurrentState,
            context.Session.Draft.Now,
            context.Session.PendingRevision,
            context.Session.CallbackScopeTracker,
            out var isProtocolViolation);

        if (isProtocolViolation)
        {
            var ex = new InvalidOperationException(receipt.Diagnostic ?? "In-transaction export query protocol violation.");
            context.Session.Poison(ex);
            throw ex;
        }

        return receipt;
    }

    /// <summary>
    /// 在当前活跃事务草稿（<c>Current</c>）上为当前所有者发现全部已授权且当前可用的公共能力目录。
    /// </summary>
    /// <param name="context">当前活跃的事务上下文。</param>
    /// <param name="modeFilter">可选的调用模式过滤掩码；为 <see cref="CapabilityAccessModes.None"/> 时返回全部允许模式。</param>
    /// <returns>按注册顺序排列的公共能力目录快照。</returns>
    public static CapabilityCatalogSnapshot DiscoverExports(
        this TransactionContext context,
        CapabilityAccessModes modeFilter = CapabilityAccessModes.None)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ValidateForExtensionCall();

        var registry = (TransactionRegistry)context.Session.Dispatcher;
        try
        {
            return registry.Catalog.Discover(
                CallerPrincipal.FromOwner(context.FrameOwner),
                context.Session.Draft.CurrentState,
                context.Session.Draft.Now,
                context.Session.PendingRevision,
                modeFilter,
                context.Session.CallbackScopeTracker);
        }
        catch (Exception ex)
        {
            context.Session.Poison(ex);
            throw;
        }
    }
}
