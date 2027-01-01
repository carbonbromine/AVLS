// ============================================================================
// 模块分层：Framework - Assembly（Avls.Framework）
// 文件职责：在同一内核下多次装配一组插件。只做名称绑定，权限仍由每个真实主体分别取得。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;

namespace Avls.Framework;

/// <summary>一组安装实例的局部名字。只有明确导入的顶层提供者保持全局名称。</summary>
/// <remarks>不自动复制插件、外部主体或权限。全局提供者看见完整调用身份，组内仍使用原有契约。</remarks>
public sealed class PluginScope
{
    private readonly HashSet<string> _imports = new(StringComparer.Ordinal);
    private readonly string _prefix;

    /// <summary>固定前缀和外部提供者。所有名均为单段，避免不同绑定指向同一主体。</summary>
    /// <param name="name">在应用中保留的首段名称。</param>
    /// <param name="imports">需要原名访问的顶层插件或主体，导入本身不授权。</param>
    /// <exception cref="ArgumentException">名称无效，或导入重复、与前缀冲突。</exception>
    public PluginScope(string name, params string[] imports)
    {
        static bool Segment(string s) => SymbolName.TryParse(s, out _) && !s.Contains('.');
        if (!Segment(name) || imports is null || imports.Any(i => !Segment(i) || i == name || !_imports.Add(i)))
            throw new ArgumentException("作用域和导入项必须是互异的单段名字。");
        Name = name;
        _prefix = name + ".";
    }

    /// <summary>安装时占用的名字首段。</summary>
    public string Name { get; }

    /// <summary>供装配者或全局提供者精确指定组内的插件、外部主体或能力。</summary>
    /// <param name="local">包含内部层次的原始名字。</param>
    /// <returns>应用内唯一的限定名。</returns>
    public string Member(string local)
    {
        if (!SymbolName.TryParse(local, out _) || Imported(local))
            throw new ArgumentException("局部成员不能占用导入项。", nameof(local));
        return new SymbolName(_prefix + local).Value;
    }

    private bool Imported(string name) => _imports.Count != 0 &&
        _imports.Contains(name.IndexOf('.') is >= 0 and var at ? name[..at] : name);

    internal string Resolve(string target) => Imported(target) ? target : _prefix + target;
    internal string Relative(string name) => name.StartsWith(_prefix, StringComparison.Ordinal) ? name[_prefix.Length..] : name;
    internal bool Contains(string full) => full == Name || full.StartsWith(_prefix, StringComparison.Ordinal);
    internal IEnumerable<string> Imports => _imports;
}

public sealed partial class AvlsApplicationBuilder
{
    // 同一作用域的所有成员必须共享同一个名称映射。保留整棵子树，避免全局插件伪装为局部调用方。
    private readonly Dictionary<string, PluginScope> _groups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PluginScope> _members = new(StringComparer.Ordinal);

    private string Install(PluginScope group, string local)
    {
        string full = group.Member(local);
        if (!_groups.TryAdd(group.Name, group) && !ReferenceEquals(_groups[group.Name], group))
            throw new ArgumentException("不能复用其他组的前缀。", nameof(group));
        if (!_members.TryAdd(full, group)) throw new InvalidOperationException("作用域成员重复。");
        return full;
    }

    /// <summary>把完整插件安装进指定作用域，其局部声明与全局装配使用相同的约束。</summary>
    /// <param name="scope">绑定组。</param>
    /// <param name="plugin">本次安装的实例。</param>
    /// <returns>当前一次性装配器。</returns>
    public AvlsApplicationBuilder AddPlugin(PluginScope scope, IAvlsPlugin plugin)
    {
        Check();
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(plugin);
        _scoped.Add(_plugins.Count, scope);
        _plugins.Add(plugin);
        return this;
    }
    private readonly Dictionary<int, PluginScope> _scoped = [];

    /// <summary>注册独立外部主体，仍需由提供者逐项授权。</summary>
    /// <param name="scope">绑定组。</param>
    /// <param name="local">主体的组内名字。</param>
    /// <returns>当前一次性装配器。</returns>
    public AvlsApplicationBuilder AddPrincipal(PluginScope scope, string local)
    {
        Check();
        ArgumentNullException.ThrowIfNull(scope);
        CheckPrincipal(scope, local);
        return AddPrincipal(Install(scope, local));
    }

    /// <summary>注册只属于本组的受限模型，仍逐项核验最终授权图。</summary>
    /// <param name="scope">绑定组。</param>
    /// <param name="local">组内的外部身份。</param>
    /// <param name="observation">组内唯一观察查询。</param>
    /// <param name="intent">组内唯一意图命令。</param>
    /// <returns>当前一次性装配器。</returns>
    public AvlsApplicationBuilder AddModelPrincipal(PluginScope scope, string local, string observation, string intent)
    {
        Check();
        ArgumentNullException.ThrowIfNull(scope);
        _ = PluginBuilder.ProviderOf(observation);
        _ = PluginBuilder.ProviderOf(intent);
        var view = scope.Member(observation);
        var write = scope.Member(intent);
        CheckPrincipal(scope, local);
        return AddModelPrincipal(Install(scope, local), view, write);
    }

    private void CheckPrincipal(PluginScope scope, string local)
    {
        if (_principals.Contains(scope.Member(local))) throw new ArgumentException("重复主体。", nameof(local));
    }

    private void ValidateGroups(IEnumerable<string> plugins)
    {
        if (_groups.Count == 0) return;
        foreach (var full in plugins.Concat(_principals))
            if (!_members.ContainsKey(full) && _groups.Values.Any(s => s.Contains(full)))
                throw new InvalidOperationException($"全局名称 {full} 占用了作用域保留的前缀。");
        if (_groups.Values.Any(g => g.Imports.Any(_groups.ContainsKey)))
            throw new InvalidOperationException("不能把另一个局部组作为全局项导入。");
    }
}
