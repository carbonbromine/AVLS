// ============================================================================
// 模块分层：Framework - Assembly（Avls.Framework）
// 文件职责：验证显式声明的命令、查询和状态读依赖，报告具体消费端、提供端、字段或授权差异。
// ============================================================================

using System.Text.Json.Nodes;

namespace Avls.Framework;

/// <summary>声明消费端依赖。仅在所有插件登记成功后检查，不调用处理器或动态谓词。</summary>
/// <remarks>输入比较线上字段、可空性和具体限制，结果也按结构比较，状态仍校验实际类型。</remarks>
public sealed partial class PluginBuilder
{
    // 只保存校验所需的声明，不向消费者发放句柄。没有输入工厂特指无参对象，不能据此跳过字段检查。
    private sealed record Requirement(string Provider, string Target, string Version, Access Modes, Type? StateType,
        Func<JsonObject>? Input, Func<JsonObject>? Output);
    private readonly List<Requirement> _requirements = [];

    /// <summary>只检查命令是否导出、版本与授权模式，不要求重复声明参数或结果结构。</summary>
    public void RequireCommand(string target, Access modes = Access.Invoke, string version = "1.0") =>
        RequireCapability(target, version, CommandModes(modes));

    /// <summary>只检查查询是否导出、版本与查询授权。</summary>
    public void RequireQuery(string target, string version = "1.0") =>
        RequireCapability(target, version, Access.Query);

    private void RequireCapability(string target, string version, Access modes)
    {
        Open();
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        _requirements.Add(new(Resolve(ProviderOf(target)), Resolve(target), version, modes, null, null, null));
    }

    /// <summary>声明需要同步调用、排期或预测指定事务。构建时比较生成参数记录与消费端输入的线上结构。</summary>
    /// <typeparam name="TArgs">消费端的传输对象，字段名与约束必须匹配。</typeparam>
    /// <typeparam name="TResult">消费方期望的结果结构，空返回用 <see cref="VoidResult"/>。</typeparam>
    /// <param name="target">提供者和局部事务组成的完整名称。</param>
    /// <param name="modes">非空插件操作组合，默认 Invoke。</param>
    /// <param name="version">提供者精确版本。</param>
    /// <param name="nullableResult">是否接受可空根结果。</param>
    /// <param name="resultNullability">集合结果从外向内的元素可空性，每层用 1 表示可空、0 表示不可空。</param>
    /// <exception cref="ArgumentException">目标、版本或触发模式无效。</exception>
    /// <exception cref="InvalidOperationException">装配器已冻结或输入类型不支持。</exception>
    public void RequireCommand<TArgs, TResult>(string target, Access modes = Access.Invoke, string version = "1.0",
        bool nullableResult = false, string? resultNullability = null)
        => RequireOperation<TResult>(target, version, CommandModes(modes),
            static () => new ContractCodec<TArgs>().BindingSchema(), nullableResult, resultNullability);

    /// <summary>声明需要参数对象为空的事务，仍核对授权、结果及版本。</summary>
    /// <typeparam name="TResult">消费方期望的结果结构。</typeparam>
    /// <param name="target">事务的全限定名称。</param>
    /// <param name="modes">所需的 Invoke、Schedule 或 Predict 组合。</param>
    /// <param name="version">提供者精确版本。</param>
    /// <param name="nullableResult">是否接受空结果。</param>
    /// <param name="resultNullability">集合结果的元素可空性序列。</param>
    /// <exception cref="ArgumentException">模式、目标或版本无效。</exception>
    /// <exception cref="InvalidOperationException">声明已冻结或结果契约无效。</exception>
    public void RequireCommand<TResult>(string target, Access modes = Access.Invoke, string version = "1.0",
        bool nullableResult = false, string? resultNullability = null)
        => RequireOperation<TResult>(target, version, CommandModes(modes), null, nullableResult, resultNullability);

    /// <summary>声明必须能读取的带参查询。查询是否在某一时刻可用仍由内核动态复核。</summary>
    /// <typeparam name="TArgs">消费端查询输入记录，允许与生成器参数记录的 CLR 类型不同。</typeparam>
    /// <typeparam name="TResult">消费方期望的结果结构。</typeparam>
    /// <param name="target">查询的全限定名称。</param>
    /// <param name="version">提供者精确版本。</param>
    /// <param name="nullableResult">是否接受空结果。</param>
    /// <param name="resultNullability">集合结果的元素可空性序列。</param>
    /// <exception cref="ArgumentException">目标或版本无效。</exception>
    /// <exception cref="InvalidOperationException">声明已冻结或契约类型不支持。</exception>
    public void RequireQuery<TArgs, TResult>(string target, string version = "1.0",
        bool nullableResult = false, string? resultNullability = null)
        => RequireOperation<TResult>(target, version, Access.Query,
            static () => new ContractCodec<TArgs>().BindingSchema(), nullableResult, resultNullability);

    /// <summary>声明必须可读取的无参查询，输入只接受空对象。</summary>
    /// <typeparam name="TResult">消费方期望的结果结构。</typeparam>
    /// <param name="target">查询的全限定名称。</param>
    /// <param name="version">提供者精确版本。</param>
    /// <param name="nullableResult">是否接受空结果。</param>
    /// <param name="resultNullability">集合结果的元素可空性序列。</param>
    /// <exception cref="ArgumentException">目标或版本无效。</exception>
    /// <exception cref="InvalidOperationException">声明已冻结或结果契约无效。</exception>
    public void RequireQuery<TResult>(string target, string version = "1.0",
        bool nullableResult = false, string? resultNullability = null)
        => RequireOperation<TResult>(target, version, Access.Query, null, nullableResult, resultNullability);

    /// <summary>声明必须能以指定类型读取的状态。该声明不授予读取权。</summary>
    /// <typeparam name="T">提供方状态符号的真实值类型。</typeparam>
    /// <param name="target">状态的全限定名称。</param>
    /// <param name="version">提供者精确版本。</param>
    /// <exception cref="ArgumentException">目标或版本无效。</exception>
    /// <exception cref="InvalidOperationException">声明阶段已结束。</exception>
    public void RequireState<T>(string target, string version = "1.0")
    {
        Open();
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        // ReadStates.Resolve<T> 判定的是 StateRef<T>，这里同样检查完整闭合类型，避免解包后重新解释引用。
        _requirements.Add(new(Resolve(ProviderOf(target)), Resolve(target), version, Access.None, typeof(StateRef<T>), null, null));
    }

    private static Access CommandModes(Access modes) =>
        modes != Access.None && (modes & ~(Access.Invoke | Access.Schedule | Access.Predict)) == 0
            ? modes : throw new ArgumentException("插件只能声明 Invoke、Schedule、Predict 事务依赖。", nameof(modes));

    private void RequireOperation<TResult>(string target, string version, Access modes, Func<JsonObject>? input,
        bool nullableResult, string? resultNullability)
    {
        Open();
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        _requirements.Add(new(Resolve(ProviderOf(target)), Resolve(target), version, modes, null, input,
            () => new ContractCodec<TResult>(nullableResult, collectionNullability: resultNullability).BindingSchema()));
    }

    internal void ValidateRequirements(IReadOnlyDictionary<string, PluginBuilder> providers, Bindings table)
    {
        foreach (var need in _requirements)
        {
            // 1. 先定位类型和精确版本，避免同名但不同种类的能力被误认作正确依赖。
            InvalidOperationException Mismatch(string expected, string actual, Exception? cause = null) =>
                new($"消费者 {Id}，提供者 {need.Provider}，目标 {need.Target}，需要 {expected}，实际 {actual}。", cause);
            JsonObject ExpectedShape(Func<JsonObject> create)
            {
                // 错误的消费端类型也要保留目标与两端信息。禁止退化为弱类型匹配或跳过验证。
                try { return create(); }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or OverflowException)
                {
                    throw Mismatch("可绑定的消费端契约", ex.Message, ex);
                }
            }
            if (!providers.TryGetValue(need.Provider, out var provider))
                throw Mismatch("安装提供者", "未安装");
            if (provider._version != need.Version)
                throw Mismatch($"版本 {need.Version}", $"版本 {provider._version}");

            bool own = provider == this;
            if (need.Modes == Access.None)
            {
                var state = table.State(need.Target) ?? throw Mismatch("状态", "未注册");
                var bound = state.Symbol.GetType();
                if (bound != need.StateType) throw Mismatch($"状态类型 {need.StateType}", bound.ToString());
                if (!own && !provider._readers.Any(grant => grant.Reader == Id && grant.Symbol == state.Symbol))
                    throw Mismatch("状态读授权", "未获授权");
                continue;
            }

            bool query = need.Modes == Access.Query;
            var op = table.Find(need.Target, query) ?? throw Mismatch(query ? "查询" : "命令", "未注册");
            var policy = provider._policies[(need.Target, query)];
            if (!own && !policy.Exported) throw Mismatch("公开能力", "私有能力");

            // 2. 合并同一目标、同一种类与同一直接调用方的分次授权，仍与触发上限求交。
            var modes = op.Contract.Modes;
            if (!own)
            {
                var granted = Access.None;
                foreach (var grant in provider._grants)
                {
                    if (grant.Principal == Id && $"{provider.Id}.{grant.Name}" == need.Target &&
                        (grant.Modes == Access.Query) == query) granted |= grant.Modes;
                }
                modes &= granted;
            }
            if ((modes & need.Modes) != need.Modes) throw Mismatch($"模式 {need.Modes}", $"可用模式 {modes}");
            if (!own && need.Modes.HasFlag(Access.Predict) && policy.Consumable != true)
                throw Mismatch("跨插件预测可消费", "必达命令");

            // 3. 输入和结果都按结构比较，消费端不依赖提供方的 CLR 类型。
            // 未声明本地结构时仅要求操作、版本和授权，运行时仍使用提供方完整校验器。
            if (need.Output is null) continue;
            var supplied = policy.Input();
            if (need.Input is null)
            {
                if (supplied["properties"] is not JsonObject { Count: 0 } ||
                    supplied["type"] is not JsonValue type || type.GetValue<string>() != "object")
                    throw Mismatch("无参对象", "存在参数或非对象输入");
            }
            else if (Difference(ExpectedShape(need.Input), supplied, "输入") is { } input)
                throw Mismatch(input.Expected, input.Actual);
            if (Difference(ExpectedShape(need.Output), policy.Output(), "结果") is { } output)
                throw Mismatch(output.Expected, output.Actual);
        }
    }

    // 只在装配期寻找首个差异，报出字段路径和约束，不把整个 Schema 展开成超长错误。
    private static (string Expected, string Actual)? Difference(JsonNode? expected, JsonNode? actual, string path)
    {
        if (expected is JsonObject left && actual is JsonObject right)
        {
            foreach (string key in left.Select(pair => pair.Key).Union(right.Select(pair => pair.Key), StringComparer.Ordinal))
            {
                if (Difference(left[key], right[key], $"{path}.{key}") is { } error) return error;
            }
            return null;
        }
        if (JsonNode.DeepEquals(expected, actual)) return null;
        static string Describe(JsonNode? node)
        {
            string text = node?.ToJsonString() ?? "无此项";
            return text.Length <= 120 ? text : text[..120] + "…";
        }
        return ($"{path} {Describe(expected)}", $"{path} {Describe(actual)}");
    }
}
