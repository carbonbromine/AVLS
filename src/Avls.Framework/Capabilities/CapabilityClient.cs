// ============================================================================
// 模块分层：Framework - Capabilities
// 文件职责：对绑定外部主体投影工具，名称和静态符号均进入唯一的宿主接纳与查询路径。
// ============================================================================

using System.Text.Json;
using Avls.Hosting;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;

namespace Avls.Framework;

/// <summary>受限的外部调用入口，持有者不能替换身份或获得管理快照。</summary>
/// <remarks>慢速推理应在调用之间完成。发现结果只是一个版本的视图，执行时再次鉴权。</remarks>
public sealed partial class CapabilityClient
{
    private readonly RuntimeClient _client;
    private readonly BoundedKernelHost _host;
    private readonly Bindings _table;

    private readonly bool _model;
    private readonly PluginScope? _scope;

    internal CapabilityClient(RuntimeClient client, BoundedKernelHost host, Bindings table, bool model = false)
    {
        _client = client;
        _host = host;
        _table = table;
        _scope = table.Group(Bindings.Identify(client.Principal));
        _model = model;
    }

    /// <summary>列出当前主体在一个已提交根上可用的工具。</summary>
    /// <param name="mode">请求的模式，默认返回全部可用模式。</param>
    /// <returns>带版本和完整输入输出契约的工具列表。</returns>
    public IReadOnlyList<CapabilityContract> Discover(Access mode = Access.None) =>
        _host.Status == RuntimeStatus.Closed ? [] : _table.Project(_client.Discover((CapabilityAccessModes)mode), _scope);

    private CallResult<T> Failure<T>(CallStatus status)
    {
        var snapshot = _host.GetSnapshot();
        return new(_host.Status == RuntimeStatus.Closed ? CallStatus.Closed : status,
            snapshot.Revision.Value, TimeSpan.FromTicks(snapshot.Now.Ticks));
    }

    private static EncodedValue? Encode(object? args)
    {
        try { return ContractJson.EncodeArguments(args); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>查询已授权的契约，返回独立的只读结果和读取版本。</summary>
    public CallResult<JsonElement> Query(CapabilityRef target, object? args = null)
    {
        if (_host.Status == RuntimeStatus.Closed) return Failure<JsonElement>(CallStatus.Closed);
        var bytes = Encode(args);
        if (bytes is null) return Failure<JsonElement>(CallStatus.InvalidInput);
        var op = _table.Find(_scope?.Resolve(target.Name) ?? target.Name, true, target.Version);
        if (op?.Query is not { } handle)
            return Failure<JsonElement>(CallStatus.Unauthorized);
        var receipt = _client.Query(handle, bytes);
        var status = receipt.Status switch
        {
            QueryStatus.Succeeded => CallStatus.Succeeded,
            QueryStatus.InvalidInput => CallStatus.InvalidInput,
            QueryStatus.NotAvailable => CallStatus.NotAvailable,
            QueryStatus.Faulted => CallStatus.Faulted,
            _ => CallStatus.Unauthorized
        };
        return new(status, receipt.Revision.Value, TimeSpan.FromTicks(receipt.Now.Ticks), receipt.HasResult,
            receipt.HasResult ? ContractJson.ReadResult(receipt.Result!) : default);
    }

    /// <summary>提交一次同刻请求。回执区分接纳、最终结算和业务结果。</summary>
    public async Task<CallResult<JsonElement>> ExecuteAsync(CapabilityRef target, object? args = null,
        CancellationToken ct = default)
    {
        // 1. 先封存参数，防止异步排队期间调用方修改原对象。未知与未授权统一为拒绝。
        var bytes = Encode(args);
        if (bytes is null) return Failure<JsonElement>(CallStatus.InvalidInput);
        var op = _table.Find(_scope?.Resolve(target.Name) ?? target.Name, false, target.Version);
        if (op?.Transaction is not { } handle)
            return Failure<JsonElement>(CallStatus.Rejected);

        // 2. 结算可能晚于接纳，也可能因关闭或预算只留下工作号。禁止凭接纳推断成功。
        var r = await _host.SubmitExecuteAsync(_client, handle, bytes, ct).ConfigureAwait(false);
        return new(Map(r.Status), r.SettlementRevision.Value, TimeSpan.FromTicks(r.Now.Ticks), r.HasResult,
            r.HasResult ? ContractJson.ReadResult(r.Result!) : default, r.WorkId?.IssuanceSerial,
            r.Rejection?.Code, r.AdmissionRevision.Value)
        {
            Limit = r.Limit,
            Work = r.WorkId is { } id ? new(id, _client.Principal) : null
        };
    }

    /// <summary>请求登记一个到期动作，执行时复核动态条件。</summary>
    /// <param name="name">事务全名。</param>
    /// <param name="at">绝对逻辑时刻。</param>
    /// <param name="args">输入对象。</param>
    /// <param name="ct">接纳前撤销令牌。</param>
    /// <returns>接纳回执，无业务结果。</returns>
    public async Task<CallResult<VoidResult>> ScheduleAsync(string name, TimeSpan at, object? args = null,
        CancellationToken ct = default)
    {
        var bytes = Encode(args);
        if (bytes is null) return Failure<VoidResult>(CallStatus.InvalidInput);
        if (_table.Find(_scope?.Resolve(name) ?? name, false)?.Transaction is not { } handle) return Failure<VoidResult>(CallStatus.Rejected);
        var r = await _host.SubmitScheduleAsync(_client, handle, bytes, new(at.Ticks), ct: ct).ConfigureAwait(false);
        var status = r.Status switch
        {
            AdmissionStatus.Accepted => CallStatus.Accepted,
            AdmissionStatus.Cancelled => CallStatus.Cancelled,
            AdmissionStatus.Faulted => CallStatus.Faulted,
            AdmissionStatus.BudgetExhausted => CallStatus.BudgetExhausted,
            AdmissionStatus.Closed => CallStatus.Closed,
            _ => CallStatus.Rejected
        };
        return new(status, r.Revision.Value, TimeSpan.FromTicks(r.Now.Ticks), WorkId: r.WorkId?.IssuanceSerial,
            AdmissionRevision: r.Revision.Value)
        {
            Limit = r.Limit,
            Work = r.WorkId is { } id ? new(id, _client.Principal) : null
        };
    }

    private static CallStatus Map(ExecuteStatus status) => status switch
    {
        ExecuteStatus.Committed => CallStatus.Committed,
        ExecuteStatus.Rejected => CallStatus.Rejected,
        ExecuteStatus.Closed => CallStatus.Closed,
        ExecuteStatus.Cancelled => CallStatus.Cancelled,
        ExecuteStatus.BudgetExhausted => CallStatus.BudgetExhausted,
        _ => CallStatus.Faulted
    };
}
