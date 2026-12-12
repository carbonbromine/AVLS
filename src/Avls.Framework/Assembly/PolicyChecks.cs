// ============================================================================
// 模块分层：Framework - Assembly（Avls.Framework）
// 文件职责：在生成和手写声明归一后，核对模型的操作种类、失败策略与全部提供者授权。
// ============================================================================

using System.Text.Json.Nodes;
using Avls.Kernel.Foundation.Primitives;

namespace Avls.Framework;

/// <summary>在冻结前核查提供方的显式声明，运行时仍使用内核独占的授权信息。</summary>
public sealed partial class PluginBuilder
{
    // 键必须带种类，否则同名查询可能给一个未授权命令提供错误的授权证据。
    // 策略只在装配时有用。Schema 工厂按需调用，Bind 后连同清单一起释放。
    private sealed record Policy(bool Exported, bool Dynamic, bool? Consumable,
        Func<JsonObject> Input, Func<JsonObject> Output);
    private readonly Dictionary<(string Name, bool Query), Policy> _policies = [];

    internal static string ProviderOf(string target)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        int separator = target.LastIndexOf('.');
        if (separator <= 0 || !SymbolName.TryParse(target[..separator], out _) ||
            !SymbolName.TryParse(target[(separator + 1)..], out _))
            throw new ArgumentException("目标必须由合法插件名和局部名组成。", nameof(target));
        return target[..separator];
    }

    internal void ValidateFailureDeclarations(Bindings table)
    {
        foreach (var ((name, query), policy) in _policies)
        {
            if (query || !policy.Exported || !policy.Dynamic || policy.Consumable.HasValue) continue;
            var operation = table.Find(name, false) ?? throw new InvalidOperationException($"未绑定命令 {name}。");
            if ((operation.Contract.Modes & (Access.Execute | Access.Schedule)) != 0)
                throw new InvalidOperationException($"动态命令 {name} 缺少显式 Consumable 声明。");
        }
    }

    internal Access ValidateModelGrants(string id, string observation, string intent, Bindings table)
    {
        // 1. 状态槽位属于所有者读接口，禁止将模型身份混作读取者。查询必须是提供方主动导出的观察。
        if (_readers.Any(reader => reader.Reader == id))
            throw new InvalidOperationException($"提供者 {Id} 不能向模型 {id} 授予状态读权限。");

        Access found = Access.None;
        foreach (var (local, principal, modes) in _grants)
        {
            if (principal != id) continue;
            string name = $"{Id}.{local}";
            bool query = modes == Access.Query;

            // 2. 必须是精确模式。Execute | Schedule 不能因包含 Execute 位就被接受。
            var op = table.Find(name, query);
            if (modes is not (Access.Execute or Access.Query) || name != (query ? observation : intent) ||
                !_policies.TryGetValue((name, query), out var declaration) || !declaration.Exported ||
                op is null || (op.Contract.Modes & modes) != modes)
                throw new InvalidOperationException($"提供者 {Id} 向模型 {id} 授予了非法操作 {modes} {name}。");

            // 3. 同时核对声明来源和实际句柄，防止遗漏策略或绑定偏差在运行时变成必达工作。
            if (!query && (declaration.Consumable != true ||
                op.Transaction?.DefaultRejectionPolicy != RejectionPolicy.Consumable))
                throw new InvalidOperationException($"模型 {id} 的意图 {name} 须显式声明 Consumable = true。");
            found |= modes;
        }
        return found;
    }
}
