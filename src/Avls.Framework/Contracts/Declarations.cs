// ============================================================================
// 模块分层：Framework - Contracts（Avls.Framework）
// 文件职责：标记显式安装的插件、同步处理函数及公开意图，供编译器生成绑定声明。
// ============================================================================

namespace Avls.Framework;

/// <summary>为插件分配跨运行实例稳定的命名空间。应用仍须显式安装该插件。</summary>
/// <param name="id">点分的小写插件标识，装配时检查合法性和重复项。</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class PluginAttribute(string id) : Attribute
{
    /// <summary>取得插件全名，不能用它代替调用者身份。</summary>
    public string Id { get; } = id;

    /// <summary>声明供依赖方核对的契约版本，默认 1.0，不执行自动迁移。</summary>
    public string Version { get; set; } = "1.0";
}

/// <summary>标记由事务帧同步执行的命令，默认仅支持内部调用。</summary>
/// <param name="name">插件内的局部命令名，须为小写标识符。</param>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class TransactionAttribute(string name) : Attribute
{
    /// <summary>获取装配时拼接到插件标识之后的局部名称。</summary>
    public string Name { get; } = name;

    /// <summary>描述命令的用途，公开命令必须声明。</summary>
    public string Description { get; set; } = "";

    /// <summary>选择可触发该命令的入口，跨所有者访问还需导出和授权。</summary>
    public Access Modes { get; set; } = Access.Invoke;

    /// <summary>业务拒绝时是否允许仅消费工作并回滚草稿。省略时保留必要工作语义。</summary>
    /// <remarks>严格装配要求动态导出的执行或排期命令明确选择，模型意图必须显式为真。投毒始终是协议故障。</remarks>
    public bool Consumable { get; set; }
}

/// <summary>标记一等只读查询，首参数须为查询上下文，禁止异步执行。</summary>
/// <param name="name">插件内的局部查询名。</param>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class QueryAttribute(string name) : Attribute
{
    /// <summary>获取不带插件名前缀的声明名称。</summary>
    public string Name { get; } = name;

    /// <summary>描述查询结果及用途，公开查询必须声明。</summary>
    public string Description { get; set; } = "";
}

/// <summary>声明公开能力。未被明确授权的其他主体仍不能调用。</summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class ExportAttribute : Attribute;

/// <summary>绑定导出能力的只读可用性谓词，实际执行仍会复核。</summary>
/// <param name="method">同一插件中接收只读上下文并返回布尔值的方法名。</param>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class AvailableWhenAttribute(string method) : Attribute
{
    /// <summary>获取供生成器静态绑定的方法名，不在运行时反射查找方法。</summary>
    public string Method { get; } = method;
}

/// <summary>为契约属性或参数声明计量单位，供工具发现时展示，不自动换算。</summary>
/// <param name="symbol">展示用单位符号。</param>
[AttributeUsage(AttributeTargets.Parameter | AttributeTargets.Property)]
public sealed class UnitAttribute(string symbol) : Attribute
{
    /// <summary>获取写入 JSON Schema 扩展项的单位。</summary>
    public string Symbol { get; } = symbol;
}

/// <summary>表示已成功返回的无值结果，线上编码固定为 JSON null，回执仍具有结果。</summary>
public readonly record struct VoidResult;
