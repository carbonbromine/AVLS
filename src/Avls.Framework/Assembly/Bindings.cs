// ============================================================================
// 模块分层：Framework - Assembly
// 文件职责：分开声明与绑定，冻结每个运行实例的局部符号表，公开目录仅投影内核授权结果。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;

namespace Avls.Framework;

internal sealed record StateSlot(StateHandle Handle, StateContract Contract, object Symbol);
internal sealed record Operation(CapabilityContract Contract, TransactionHandle? Transaction, QueryHandle? Query);

// 对外不可枚举的目录。每种操作各有一个槽，同名命令和查询靠种类区分，版本由单次安装固定。
internal sealed class Bindings
{
    private readonly Dictionary<string, StateSlot> _states = [];
    private readonly Dictionary<(string, bool), Operation> _operations = [];
    // 缺失的可选依赖只描述安装情况，不参与授权。按调用插件区分，避免泄露未声明的目录信息。
    private readonly HashSet<(string Consumer, string Provider)> _missing = [];
    private bool _frozen;
    private readonly Dictionary<string, PluginScope> _members;

    internal Bindings(Dictionary<string, PluginScope>? members = null) =>
        _members = members is null ? [] : new(members, StringComparer.Ordinal);

    internal PluginScope? Group(string id) => _members.Count == 0 ? null : _members.GetValueOrDefault(id);
    internal string Full(string plugin, string name) => name.Contains('.')
        ? Group(plugin)?.Resolve(name) ?? name : $"{plugin}.{name}";
    internal string Relative(string plugin, string name) => Group(plugin)?.Relative(name) ?? name;

    internal void Missing(string consumer, string provider)
    {
        if (_frozen) throw new InvalidOperationException("装配已冻结。");
        _missing.Add((consumer, provider));
    }

    internal bool IsMissing(string consumer, string name) =>
        name.LastIndexOf('.') is > 0 and var end && _missing.Contains((consumer, Group(consumer)?.Resolve(name[..end]) ?? name[..end]));

    internal void Add(StateSlot state)
    {
        if (_frozen) throw new InvalidOperationException("状态目录已冻结。");
        _states.Add(state.Contract.Name, state);
    }

    internal void Add(Operation operation)
    {
        if (_frozen) throw new InvalidOperationException("能力目录已冻结。");
        _operations.Add((operation.Contract.Name, operation.Query.HasValue), operation);
    }

    internal void Freeze() => _frozen = true;
    internal IEnumerable<StateSlot> States => _states.Values;
    internal StateSlot? State(string name) => _states.GetValueOrDefault(name);
    internal Operation? Find(string name, bool query, string version) =>
        Find(name, query) is { } op && op.Contract.Version == version ? op : null;
    internal Operation? Find(string name, bool query) =>
        _operations.TryGetValue((name, query), out var op) ? op : null;

    internal static string Identify(CallerPrincipal caller) => caller.Kind switch
    {
        CallerPrincipalKind.Owner => caller.Owner.Name.Value,
        CallerPrincipalKind.External => caller.ExternalPrincipal.Name.Value,
        _ => string.Empty
    };

    internal IReadOnlyList<CapabilityContract> Project(CapabilityCatalogSnapshot snapshot, PluginScope? group = null)
    {
        // 只从已过滤的句柄出发。绝不能先列出所有名字，再用客户端筛掉隐藏项。
        return snapshot.Exports.Select(item =>
        {
            var local = item.Transaction?.Name ?? item.Query.GetValueOrDefault().Name;
            var op = _operations[($"{item.Owner.Name.Value}.{local.Value}", item.Query.HasValue)];
            return op.Contract with
            {
                Name = group?.Relative(op.Contract.Name) ?? op.Contract.Name,
                Modes = (Access)item.AllowedModes,
                Revision = snapshot.Revision.Value,
                Now = TimeSpan.FromTicks(snapshot.Now.Ticks)
            };
        }).ToArray();
    }
}

/// <summary>单插件声明作用域。实例仅可添加自身定义，无法签发身份或修改别人的授权。</summary>
/// <remarks>所有引用都延迟至全体声明完成后解析。生成器填入强类型处理函数，无需运行时扫描处理方法。</remarks>
public sealed partial class PluginBuilder
{
    internal string Id { get; }
    private readonly string _version;
    private bool _sealed;
    private readonly HashSet<(string, string)> _symbols = [];
    private readonly Dictionary<string, (bool Required, string? Version)> _dependencies = [];
    private readonly List<Action<KernelRuntimeBuilder, Bindings, OwnerId>> _declare = [];
    private readonly List<Action<KernelRuntimeBuilder, Bindings, OwnerId>> _bind = [];
    private readonly List<(string Name, string Principal, Access Modes)> _grants = [];
    private readonly List<(string Name, object Symbol, string Reader)> _readers = [];

    private readonly PluginScope? _scope;
    private string Resolve(string target) => _scope?.Resolve(target) ?? target;

    internal PluginBuilder(string id, string version, PluginScope? scope = null)
    {
        Id = id;
        _version = version;
        _scope = scope;
    }

    private void Open()
    {
        if (_sealed) throw new InvalidOperationException("声明期已结束。");
    }

    private string Define(string name, string kind)
    {
        Open();
        if (!SymbolName.TryParse(name, out _) || name.Contains('.') || !_symbols.Add((kind, name)))
            throw new ArgumentException($"非法或重复的本地符号 {Id}.{name}。");
        return $"{Id}.{name}";
    }

    /// <summary>声明必需的插件。依赖本身不授予任何访问权。</summary>
    /// <param name="pluginId">全限定插件名。</param>
    /// <param name="version">可选的精确版本。</param>
    public void Require(string pluginId, string? version = null) => Dependency(pluginId, true, version);

    /// <summary>声明可缺失的插件，缺失时调用返回不可用。</summary>
    /// <param name="pluginId">全限定插件名。</param>
    /// <param name="version">存在时要求的精确版本。</param>
    public void Optional(string pluginId, string? version = null) => Dependency(pluginId, false, version);

    private void Dependency(string id, bool required, string? version)
    {
        Open();
        _ = new SymbolName(id);
        _dependencies.Add(Resolve(id), (required, version));
    }

    /// <summary>只对本插件拥有的公开能力批准指定操作。</summary>
    /// <param name="local">本地名称。</param>
    /// <param name="principal">目标插件或已注册外部身份。</param>
    /// <param name="modes">非空操作组合，查询单独授予。</param>
    public void Grant(string local, string principal, Access modes)
    {
        Open();
        _grants.Add((local, Resolve(principal), modes));
    }

    /// <summary>向指定插件授予自有状态的读取权。</summary>
    /// <typeparam name="T">状态类型。</typeparam>
    /// <param name="state">本地符号。</param>
    /// <param name="pluginId">目标插件。</param>
    public void GrantRead<T>(StateRef<T> state, string pluginId)
    {
        Open();
        _readers.Add((state.Name, state, Resolve(pluginId)));
    }

    /// <summary>供生成器声明状态，实际句柄在本次装配时创建。</summary>
    /// <typeparam name="T">状态契约。</typeparam>
    /// <param name="state">不持有运行时身份的局部符号。</param>
    public void RegisterState<T>(StateRef<T> state)
    {
        var full = Define(state.Name, "state");
        _declare.Add((kernel, table, owner) =>
        {
            var handle = kernel.RegisterState(owner, new(state.Name), state.Initial, new(state.Codec.Validate));
            table.Add(new StateSlot(handle, new(full, _version, state.Description, state.Codec.Schema), state));
        });
    }

    /// <summary>生成器专用的事务声明，编解码和校验绑定到同一契约。</summary>
    /// <typeparam name="TArgs">自动生成的参数对象。</typeparam>
    /// <typeparam name="TResult">业务结果或空结果标记。</typeparam>
    /// <param name="name">本地名。</param>
    /// <param name="description">业务说明。</param>
    /// <param name="modes">触发上限。</param>
    /// <param name="consumable">是否允许业务拒绝消费工作。</param>
    /// <param name="exported">是否允许配置外部访问。</param>
    /// <param name="available">可选的同步只读谓词。</param>
    /// <param name="handler">生成的同步方法适配器。</param>
    /// <param name="nullableResult">是否允许空返回。</param>
    /// <param name="resultNullability">集合元素的可空性。</param>
    public void Transaction<TArgs, TResult>(string name, string description, Access modes, bool consumable,
        bool exported, Func<PluginReadContext, bool>? available, Func<PluginTransactionContext, TArgs, TResult> handler,
        bool nullableResult, string? resultNullability = null)
        => DeclareTransaction(name, description, modes, consumable, exported, available, handler,
            nullableResult, resultNullability);

    /// <summary>声明事务并保留拒绝策略是否出现在源码中的信息，供完整装配核验。</summary>
    /// <remarks>旧版布尔接口同样委托到这里。声明意图只在构建阶段存在，运行期最终授权归内核。</remarks>
    /// <typeparam name="TArgs">处理器的输入记录。</typeparam>
    /// <typeparam name="TResult">返回类型，空返回使用 <see cref="VoidResult"/>。</typeparam>
    /// <param name="name">当前插件内部名称。</param>
    /// <param name="description">导出时必需的用途说明。</param>
    /// <param name="modes">命令可用的触发模式。</param>
    /// <param name="consumable">空表示未声明，假表示显式必达，真表示可消费拒绝。</param>
    /// <param name="exported">是否允许配置授权与动态条件。</param>
    /// <param name="available">只读动态条件，为空时不设门控。</param>
    /// <param name="handler">同步执行的命令回调。</param>
    /// <param name="nullableResult">结果是否允许空值。</param>
    /// <param name="resultNullability">嵌套集合元素的引用可空性。</param>
    /// <exception cref="InvalidOperationException">声明阶段已结束，或名称、说明、数据契约无效。</exception>
    /// <exception cref="ArgumentException">触发模式无效或为私有命令设置了公开门控。</exception>
    public void DeclareTransaction<TArgs, TResult>(string name, string description, Access modes, bool? consumable,
        bool exported, Func<PluginReadContext, bool>? available, Func<PluginTransactionContext, TArgs, TResult> handler,
        bool nullableResult, string? resultNullability = null)
    {
        var full = Define(name, "transaction");
        if (description.Length > 512 || (exported && string.IsNullOrWhiteSpace(description)))
            throw new InvalidOperationException("能力描述为空或过长。");
        var input = new ContractCodec<TArgs>();
        var output = new ContractCodec<TResult>(nullableResult, collectionNullability: resultNullability);
        if (modes == Access.None || (modes & ~(Access.Invoke | Access.Execute | Access.Schedule | Access.Predict)) != 0)
            throw new ArgumentException("事务触发模式无效。");
        _policies.Add((full, false), new(exported, available is not null, consumable,
            input.BindingSchema, output.BindingSchema));
        _declare.Add((kernel, table, owner) =>
        {
            var handle = kernel.RegisterTransaction(owner, new(Id), new(name),
                (ctx, bytes) => output.Encode(handler(new(table, Id, ctx), input.Decode(bytes))),
                (TransactionPermissions)modes, new(consumable == true ? RejectionPolicy.Consumable : RejectionPolicy.MustSucceed,
                    input.Validate, output.Validate));
            table.Add(new Operation(new(full, description, input.Schema, output.Schema, _version, modes, 0, default),
                handle, null));
        });
        Expose(full, false, exported, available);
    }

    /// <summary>生成器专用的查询声明，处理器只获得有期限的只读视图。</summary>
    /// <typeparam name="TArgs">自动生成的参数对象。</typeparam>
    /// <typeparam name="TResult">查询结果类型。</typeparam>
    /// <param name="name">本地名。</param>
    /// <param name="description">查询说明。</param>
    /// <param name="exported">是否公开。</param>
    /// <param name="available">可选门控。</param>
    /// <param name="handler">只读处理器。</param>
    /// <param name="nullableResult">结果是否允许空值。</param>
    /// <param name="resultNullability">集合元素的可空性。</param>
    public void Query<TArgs, TResult>(string name, string description, bool exported,
        Func<PluginReadContext, bool>? available, Func<PluginQueryContext, TArgs, TResult> handler,
        bool nullableResult, string? resultNullability = null)
    {
        var full = Define(name, "query");
        if (description.Length > 512 || (exported && string.IsNullOrWhiteSpace(description)))
            throw new InvalidOperationException("能力描述为空或过长。");
        var input = new ContractCodec<TArgs>();
        var output = new ContractCodec<TResult>(nullableResult, collectionNullability: resultNullability);
        _policies.Add((full, true), new(exported, available is not null, null,
            input.BindingSchema, output.BindingSchema));
        _declare.Add((kernel, table, owner) =>
        {
            var handle = kernel.RegisterQuery(owner, new(Id), new(name),
                (ctx, bytes) => output.Encode(handler(new(table, Id, ctx), input.Decode(bytes))),
                new(input.Validate, output.Validate));
            table.Add(new Operation(new(full, description, input.Schema, output.Schema, _version, Access.Query, 0, default),
                null, handle));
        });
        Expose(full, true, exported, available);
    }

    private void Expose(string full, bool query, bool exported, Func<PluginReadContext, bool>? available)
    {
        if (!exported && available is not null) throw new ArgumentException("私有能力不能配置公开门控。");
        if (!exported) return;
        _bind.Add((kernel, table, _) =>
        {
            var op = table.Find(full, query) ?? throw new InvalidOperationException();
            var exposure = new CapabilityExposure(Availability: available is null ? null :
                (state, frame) => available(new(table, Id, state, frame.Caller)));
            if (op.Query is { } q) kernel.Export(q, exposure);
            else kernel.Export(op.Transaction!.Value, exposure);
        });
    }

    internal void Validate(IReadOnlyDictionary<string, PluginBuilder> plugins)
    {
        _sealed = true;
        foreach (var (id, dependency) in _dependencies)
        {
            if (!plugins.TryGetValue(id, out var provider))
            {
                if (!dependency.Required)
                {
                    _bind.Add((_, table, _) => table.Missing(Id, id));
                    continue;
                }
                throw new InvalidOperationException($"消费者 {Id} 要求提供者 {id}，实际未安装。");
            }
            if (dependency.Version is { } version && version != provider._version)
                throw new InvalidOperationException($"消费者 {Id} 要求提供者 {id} 版本 {version}，实际为 {provider._version}。");
        }
    }

    internal void Register(KernelRuntimeBuilder kernel, Bindings table, OwnerId owner)
    {
        foreach (var register in _declare) register(kernel, table, owner);
    }

    internal void Bind(KernelRuntimeBuilder kernel, Bindings table, Dictionary<string, CallerPrincipal> people)
    {
        // 1. 句柄在所有插件登记完成后才解析，循环声明不依赖安装顺序。
        foreach (var bind in _bind) bind(kernel, table, people[Id].Owner);
        foreach (var (local, symbol, reader) in _readers)
        {
            var slot = table.State($"{Id}.{local}");
            if (slot?.Symbol != symbol || !people.TryGetValue(reader, out var who) || who.Kind != CallerPrincipalKind.Owner)
                throw new InvalidOperationException("读授权目标或符号无效。");
            kernel.GrantRead(slot.Handle, who.Owner);
        }

        // 2. 只允许提供者对本地名授权。运行时不再查这些装配意图，唯一 ACL 留在内核。
        foreach (var (local, target, modes) in _grants)
        {
            var op = table.Find($"{Id}.{local}", modes == Access.Query);
            if (local.Contains('.') || op is null || !people.TryGetValue(target, out var who) ||
                modes == Access.None || (op.Contract.Modes & modes) != modes ||
                (who.Kind == CallerPrincipalKind.External && (modes & (Access.Invoke | Access.Predict)) != 0))
                throw new InvalidOperationException("授权主体或模式无效。");
            if (op.Query is { } q) kernel.GrantAccess(q, who, (CapabilityAccessModes)modes);
            else kernel.GrantAccess(op.Transaction!.Value, who, (CapabilityAccessModes)modes);
        }
        _grants.Clear();
        _policies.Clear();
        _requirements.Clear();
        _readers.Clear();
        _declare.Clear();
        _bind.Clear();
    }
}
