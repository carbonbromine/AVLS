// ============================================================================
// 模块分层：Framework - Runtime
// 文件职责：从显式插件清单构造一次性绑定图，先统一分配身份，再解析依赖和授权，成功才返回可启动应用。
// ============================================================================

using System.Reflection;
using Avls.Hosting;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Runtime.Execution;

namespace Avls.Framework;

/// <summary>安装插件、外部主体和时间策略的可信装配入口。</summary>
/// <remarks>每次构建产生独立目录，构建失败后也不可复用。插件无法获得此对象。</remarks>
public sealed partial class AvlsApplicationBuilder
{
    private readonly List<IAvlsPlugin> _plugins = [];
    private readonly List<string> _principals = [];
    private TimeSpan _initial;
    private TimeSpan? _interval = TimeSpan.FromMinutes(1);
    private double _speed = 1;
    private TimeProvider _source = TimeProvider.System;
    private int _depth = 16;
    private KernelRuntimeOptions _limits = new();
    private BoundedKernelHostOptions _host = new();
    private bool _built;

    private void Check()
    {
        if (_built) throw new InvalidOperationException("装配器已经冻结。");
    }

    /// <summary>显式安装一个带无参构造的插件。</summary>
    /// <typeparam name="T">编译期声明插件。</typeparam>
    /// <returns>此装配器。</returns>
    public AvlsApplicationBuilder AddPlugin<T>() where T : IAvlsPlugin, new() => AddPlugin(new T());

    /// <summary>安装一个带不可变配置的插件实例。</summary>
    /// <param name="plugin">当前应用的插件。</param>
    /// <returns>此装配器。</returns>
    public AvlsApplicationBuilder AddPlugin(IAvlsPlugin plugin)
    {
        Check();
        ArgumentNullException.ThrowIfNull(plugin);
        _plugins.Add(plugin);
        return this;
    }

    /// <summary>登记外部主体，初始没有任何访问权。</summary>
    /// <param name="id">与所有插件和其他主体不冲突的名称。</param>
    /// <returns>此装配器。</returns>
    public AvlsApplicationBuilder AddPrincipal(string id)
    {
        Check();
        _ = new SymbolName(id);
        if (_principals.Contains(id)) throw new ArgumentException("重复主体。", nameof(id));
        _principals.Add(id);
        return this;
    }

    /// <summary>设置初始逻辑时间。</summary>
    /// <param name="initial">相对于应用纪元的时间。</param>
    /// <returns>此装配器。</returns>
    public AvlsApplicationBuilder StartAt(TimeSpan initial)
    {
        Check();
        _initial = initial;
        return this;
    }

    /// <summary>只响应显式推进请求。</summary>
    /// <returns>此装配器。</returns>
    public AvlsApplicationBuilder UseManualClock()
    {
        Check();
        _interval = null;
        return this;
    }

    /// <summary>按真实经过时间产生目标，默认每分钟请求一次。</summary>
    /// <param name="interval">正的唤醒周期。</param>
    /// <param name="source">可注入单调时间源。</param>
    /// <returns>此装配器。</returns>
    public AvlsApplicationBuilder UseRealTimeClock(TimeSpan? interval = null, TimeProvider? source = null) =>
        UseAcceleratedClock(1, interval, source);

    /// <summary>按指定倍率缩放单调时间，保持同一驱动循环。</summary>
    /// <param name="speed">有限正倍率。</param>
    /// <param name="interval">请求周期，最少一毫秒。</param>
    /// <param name="source">定时器与时间戳的共同来源。</param>
    /// <returns>此装配器。</returns>
    public AvlsApplicationBuilder UseAcceleratedClock(double speed, TimeSpan? interval = null, TimeProvider? source = null)
    {
        Check();
        if (!double.IsFinite(speed) || speed <= 0) throw new ArgumentOutOfRangeException(nameof(speed));
        var period = interval ?? TimeSpan.FromMinutes(1);
        if (period.TotalMilliseconds is < 1 or > 4294967294) throw new ArgumentOutOfRangeException(nameof(interval));
        _interval = period;
        _speed = speed;
        _source = source ?? TimeProvider.System;
        return this;
    }

    /// <summary>设定单次请求预算、嵌套深度与物理队列容量。</summary>
    /// <param name="maxSteps">每次最多执行的步数。</param>
    /// <param name="maxCommits">每次最多收集的提交数。</param>
    /// <param name="maxDepth">最大帧深度。</param>
    /// <param name="queueCapacity">外部接纳队列上限。</param>
    /// <returns>此装配器。</returns>
    public AvlsApplicationBuilder WithBudgets(int maxSteps, int maxCommits, int maxDepth = 16, int queueCapacity = 1024)
    {
        Check();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSteps);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCommits);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(queueCapacity);
        _depth = maxDepth;
        _host = _host with
        {
            DefaultMaxStepsPerAdvanceRequest = maxSteps,
            DefaultMaxCommitsPerAdvanceRequest = maxCommits,
            MaxIngressQueueCapacity = queueCapacity
        };
        return this;
    }

    /// <summary>设置持续跨请求生效的容量和管理限额，独立于单次推进预算。</summary>
    /// <param name="maxSameInstantWork">每个逻辑时刻可消费的到期项数，须为正。</param>
    /// <param name="maxPendingWork">待处理表容量，须为正。</param>
    /// <param name="maxExtraWork">同刻可追加的累计额度，零禁止追加。</param>
    /// <param name="maxRecoveries">同刻允许追加的总次数，零禁止追加。</param>
    /// <param name="historyCapacity">保留提交数，零表示只查询未决项。</param>
    /// <returns>当前一次性装配器，调用顺序不影响其他预算。</returns>
    /// <exception cref="ArgumentOutOfRangeException">额度不在声明范围内。</exception>
    public AvlsApplicationBuilder WithRuntimeLimits(int maxSameInstantWork = 256, int maxPendingWork = 4096,
        int maxExtraWork = 4096, int maxRecoveries = 16, int historyCapacity = 256)
    {
        Check();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSameInstantWork);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPendingWork);
        ArgumentOutOfRangeException.ThrowIfNegative(maxExtraWork);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRecoveries);
        ArgumentOutOfRangeException.ThrowIfNegative(historyCapacity);
        _limits = _limits with
        {
            MaxSameInstantWork = maxSameInstantWork,
            MaxPendingWork = maxPendingWork,
            CommitHistoryCapacity = historyCapacity
        };
        _host = _host with { MaxExtraWorkPerInstant = maxExtraWork, MaxRecoveriesPerInstant = maxRecoveries };
        return this;
    }

    /// <summary>收集、校验和绑定全部声明，初始约束通过后返回未启动应用。</summary>
    /// <returns>独立的应用实例。</returns>
    /// <exception cref="InvalidOperationException">装配器复用、身份冲突、缺少依赖或授权不合法。</exception>
    public AvlsApplication Build()
    {
        Check();
        _built = true;
        // 注册序号参与同刻排序，显式使用安装顺序，字典仅用于具名绑定。
        var plans = new List<PluginBuilder>();
        var plugins = new Dictionary<string, PluginBuilder>();
        // 1. 只检查显式安装实例的声明属性，无目录扫描或按输入类型激活。
        for (int i = 0; i < _plugins.Count; i++)
        {
            var meta = _plugins[i].GetType().GetCustomAttribute<PluginAttribute>() ??
                throw new InvalidOperationException("插件缺少声明。");
            var scope = _scoped.GetValueOrDefault(i);
            string id = scope is null ? meta.Id : Install(scope, meta.Id);
            if (!SymbolName.TryParse(id, out _) || string.IsNullOrWhiteSpace(meta.Version) ||
                meta.Version.Length > 32 || _principals.Contains(id) ||
                !plugins.TryAdd(id, new(id, meta.Version, scope)))
                throw new InvalidOperationException("插件名称、版本无效或与现有身份冲突。");
            plans.Add(plugins[id]);
        }
        ValidateGroups(plugins.Keys);

        // 2. 先收集全图意图，再检查依赖，允许前向引用和双向声明。
        foreach (var (plugin, plan) in _plugins.Zip(plans))
        {
            plugin.Declare(plan);
            plugin.Configure(plan);
        }
        foreach (var plan in plans) plan.Validate(plugins);

        // 3. 第一次绑定分配所有主体和定义，第二次绑定安装公开属性、授权与模型。
        var kernel = new KernelRuntimeBuilder(_limits with { InitialInstant = new(_initial.Ticks), MaxInvokeDepth = _depth });
        var people = new Dictionary<string, CallerPrincipal>();
        foreach (var plan in plans)
            people.Add(plan.Id, CallerPrincipal.FromOwner(kernel.RegisterOwner(new("plugin"), new(plan.Id))));
        foreach (string id in _principals)
            people.Add(id, CallerPrincipal.FromExternal(kernel.RegisterExternalPrincipal(new("client"), new(id))));
        var table = new Bindings(_members);
        foreach (var plan in plans) plan.Register(kernel, table, people[plan.Id].Owner);
        ValidatePolicies(plans, table);
        foreach (var plan in plans) plan.Bind(kernel, table, people);
        table.Freeze();

        // 4. 初始根有任何错误就整体丢弃，此时尚未创建宿主或取得驱动租约。
        return new(kernel.Build(), table, _principals.ToDictionary(id => id, id => people[id].ExternalPrincipal),
            _plugins.OfType<IPluginLifetime>().ToArray(), _host, _interval, _speed, _source,
            _principals.Where(IsModel).ToHashSet(StringComparer.Ordinal));
    }
}
