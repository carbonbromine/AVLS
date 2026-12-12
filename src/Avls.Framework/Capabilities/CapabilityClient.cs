// ============================================================================
// 模块分层：Framework - Capabilities
// 文件职责：对绑定外部主体投影工具，名称和静态符号均进入唯一的宿主接纳与查询路径。
// ============================================================================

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

    internal CapabilityClient(RuntimeClient client, BoundedKernelHost host, Bindings table, bool model = false)
    {
        _client = client;
        _host = host;
        _table = table;
        _model = model;
    }

    /// <summary>列出当前主体在一个已提交根上可用的工具。</summary>
    /// <param name="mode">请求的模式，默认返回全部可用模式。</param>
    /// <returns>带版本和完整输入输出契约的工具列表。</returns>
    public IReadOnlyList<CapabilityContract> Discover(Access mode = Access.None) =>
        _host.Status == RuntimeStatus.Closed ? [] : _table.Project(_client.Discover((CapabilityAccessModes)mode));

    private CallResult<T> Failure<T>(CallStatus status)
    {
        var snapshot = _host.GetSnapshot();
        return new(_host.Status == RuntimeStatus.Closed ? CallStatus.Closed : status,
            snapshot.Revision.Value, TimeSpan.FromTicks(snapshot.Now.Ticks));
    }

    private static EncodedValue? Encode(object? args, bool json)
    {
        try { return json ? ContractJson.EncodeJson((string)args!) : ContractJson.EncodeArguments(args); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>同步读取已授权查询，不接触可写草稿。</summary>
    /// <typeparam name="T">提供者声明的查询结果类型。</typeparam>
    /// <param name="name">全限定名。</param>
    /// <param name="args">参数对象，无参时省略。</param>
    /// <returns>读取版本及独立解码值。</returns>
    public CallResult<T> Query<T>(string name, object? args = null) => Read<T>(name, args, false);

    /// <summary>以静态契约执行同步只读查询。</summary>
    /// <typeparam name="TArgs">输入对象。</typeparam>
    /// <typeparam name="TResult">声明的返回值。</typeparam>
    /// <param name="symbol">带版本的查询名。</param>
    /// <param name="args">输入。</param>
    /// <returns>相同路径产生的查询回执。</returns>
    public CallResult<TResult> Query<TArgs, TResult>(CapabilityRef<TArgs, TResult> symbol, TArgs args) =>
        Read<TResult>(symbol.Name, args, false, symbol.Version);

    /// <summary>模型适配器的严格 JSON 查询入口。</summary>
    /// <param name="name">工具全名。</param>
    /// <param name="json">原始参数对象文本。</param>
    /// <returns>原始 JSON 结果与版本，不返回内部诊断。</returns>
    public CallResult<string> QueryJson(string name, string json) => Read<string>(name, json, true);

    private CallResult<T> Read<T>(string name, object? args, bool json, string? version = null)
    {
        if (_host.Status == RuntimeStatus.Closed) return Failure<T>(CallStatus.Closed);
        var bytes = Encode(args, json);
        if (bytes is null) return Failure<T>(CallStatus.InvalidInput);
        var op = _table.Find(name, true, version);
        if (op?.Query is not { } handle || (!json && op.ResultType != typeof(T)))
            return Failure<T>(CallStatus.Unauthorized);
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
            receipt.HasResult ? op.DecodeAs<T>(receipt.Result!, json) : default);
    }

    /// <summary>通过有界宿主提交一次同刻请求，返回实际结算状态。</summary>
    /// <typeparam name="T">声明的业务结果类型。</typeparam>
    /// <param name="name">全限定事务名。</param>
    /// <param name="args">输入对象。</param>
    /// <param name="ct">接纳前撤销令牌。</param>
    /// <returns>含工作号、接纳与结算版本的回执。</returns>
    public Task<CallResult<T>> ExecuteAsync<T>(string name, object? args = null, CancellationToken ct = default) =>
        Submit<T>(name, args, false, ct);

    /// <summary>提交无返回值动作，成功时仍具有空结果。</summary>
    /// <param name="name">事务全名。</param>
    /// <param name="args">参数对象。</param>
    /// <param name="ct">接纳前撤销令牌。</param>
    /// <returns>最终执行回执。</returns>
    public Task<CallResult<VoidResult>> ExecuteAsync(string name, object? args = null, CancellationToken ct = default) =>
        Submit<VoidResult>(name, args, false, ct);

    /// <summary>按版本化符号提交请求。</summary>
    /// <typeparam name="TArgs">参数契约。</typeparam>
    /// <typeparam name="TResult">结果契约。</typeparam>
    /// <param name="symbol">静态引用。</param>
    /// <param name="args">输入对象。</param>
    /// <param name="ct">撤销令牌。</param>
    /// <returns>实际结算回执。</returns>
    public Task<CallResult<TResult>> ExecuteAsync<TArgs, TResult>(CapabilityRef<TArgs, TResult> symbol, TArgs args,
        CancellationToken ct = default) => Submit<TResult>(symbol.Name, args, false, ct, symbol.Version);

    /// <summary>以原始 JSON 文本提交工具调用。</summary>
    /// <param name="name">工具全名。</param>
    /// <param name="json">未经宽松反序列化的输入。</param>
    /// <param name="ct">接纳前撤销令牌。</param>
    /// <returns>执行状态和结果文本，成功的空值为四字符 JSON。</returns>
    public Task<CallResult<string>> ExecuteJsonAsync(string name, string json, CancellationToken ct = default) =>
        Submit<string>(name, json, true, ct);

    private async Task<CallResult<T>> Submit<T>(string name, object? args, bool json, CancellationToken ct, string? version = null)
    {
        // 1. 先封存参数，防止异步排队期间调用方修改原对象。未知与未授权统一为拒绝。
        var bytes = Encode(args, json);
        if (bytes is null) return Failure<T>(CallStatus.InvalidInput);
        var op = _table.Find(name, false, version);
        if (op?.Transaction is not { } handle || (!json && op.ResultType != typeof(T)))
            return Failure<T>(CallStatus.Rejected);

        // 2. 结算可能晚于接纳，也可能因关闭或预算只留下工作号。禁止凭接纳推断成功。
        var r = await _host.SubmitExecuteAsync(_client, handle, bytes, ct).ConfigureAwait(false);
        return new(Map(r.Status), r.SettlementRevision.Value, TimeSpan.FromTicks(r.Now.Ticks), r.HasResult,
            r.HasResult ? op.DecodeAs<T>(r.Result!, json) : default, r.WorkId?.IssuanceSerial,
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
        var bytes = Encode(args, false);
        if (bytes is null) return Failure<VoidResult>(CallStatus.InvalidInput);
        if (_table.Find(name, false)?.Transaction is not { } handle) return Failure<VoidResult>(CallStatus.Rejected);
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
