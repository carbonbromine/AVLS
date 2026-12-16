// ============================================================================
// 模块分层：Framework - Plugins
// 文件职责：提供静态插件声明、纯符号引用和受限的操作结果，所有运行时身份只存在于绑定表。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;

using Avls.Kernel.Runtime.Execution;

namespace Avls.Framework;

/// <summary>显式安装的插件。业务只实现配置，声明实现由生成器提供。</summary>
/// <remarks>配置和声明仅在构建时调用，不可在字段中持有权威业务状态。</remarks>
public interface IAvlsPlugin
{
    /// <summary>声明依赖、授权及演化规则。</summary>
    /// <param name="builder">仅本插件有效的装配作用域。</param>
    void Configure(PluginBuilder builder) { }

    /// <summary>由编译期清单注册状态符号和适配器。</summary>
    /// <param name="builder">当前声明作用域。</param>
    void Declare(PluginBuilder builder);
}

/// <summary>可选的插件生命周期，启动阶段没有写入状态的权限。</summary>
public interface IPluginLifetime
{
    /// <summary>准备外部资源，失败时应用逆序关闭先前成功的插件。</summary>
    /// <param name="stopping">停止应用时取消的令牌，交给外部工作。</param>
    /// <returns>资源准备任务，不应等待长时间业务请求。</returns>
    ValueTask StartAsync(CancellationToken stopping);

    /// <summary>取消后等待外部工作退出并释放资源。</summary>
    /// <returns>释放完成任务。</returns>
    ValueTask StopAsync();
}

/// <summary>逐项声明的触发权限，查询与命令不能混用。</summary>
[Flags]
public enum Access
{
    /// <summary>发现时不限制模式。</summary>
    None = 0,
    /// <summary>外部同刻执行。</summary>
    Execute = 1,
    /// <summary>根内同步嵌套。</summary>
    Invoke = 2,
    /// <summary>接纳到期工作。</summary>
    Schedule = 4,
    /// <summary>在时间边界执行预测。</summary>
    Predict = 8,
    /// <summary>只读调用。</summary>
    Query = 16
}

/// <summary>区分接纳、结算、只读和暂定结果。</summary>
public enum CallStatus
{
    /// <summary>查询、推进或根内暂定调用成功。</summary>
    Succeeded,
    /// <summary>实际事务已经结算并发布。</summary>
    Committed,
    /// <summary>已接纳，执行结果尚未确定。</summary>
    Accepted,
    /// <summary>调用或业务被拒绝。</summary>
    Rejected,
    /// <summary>输入不符合契约。</summary>
    InvalidInput,
    /// <summary>动态条件不成立。</summary>
    NotAvailable,
    /// <summary>目标未知或未获授权。</summary>
    Unauthorized,
    /// <summary>协议故障或必要工作失败。</summary>
    Faulted,
    /// <summary>应用或接纳通道已关闭。</summary>
    Closed,
    /// <summary>请求已撤销。</summary>
    Cancelled,
    /// <summary>已触及驱动或队列预算。</summary>
    BudgetExhausted
}

/// <summary>调用回执。事务内成功只在当前草稿有效，外部执行只有 Committed 表示最终成功。</summary>
/// <typeparam name="T">已验证的返回契约。</typeparam>
/// <param name="Status">执行阶段或失败原因。</param>
/// <param name="Revision">结算、读取或拟提交版本。</param>
/// <param name="Now">逻辑时刻。</param>
/// <param name="HasResult">区分成功空值和缺失结果。</param>
/// <param name="Result">调用和查询返回独立的只读 JSON 值，成功空值为 JSON null。</param>
/// <param name="WorkId">已签发的工作序号。</param>
/// <param name="Code">可公开的业务拒绝码。</param>
/// <param name="AdmissionRevision">已接纳工作所在的版本。</param>
public sealed record CallResult<T>(CallStatus Status, long Revision, TimeSpan Now, bool HasResult = false,
    T? Result = default, long? WorkId = null, string? Code = null, long? AdmissionRevision = null)
{
    /// <summary>结构化预算来源，独立于工作是否接纳。</summary>
    /// <value>尚未签发工作时可以按业务键重试，已签发时先检查原工作。</value>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public BudgetLimit Limit { get; init; }

    /// <summary>调用主体可用来查询或申请取消的实例内引用。</summary>
    /// <value>未接纳时为空，序列化后不能作为工作凭据使用。</value>
    [System.Text.Json.Serialization.JsonIgnore]
    public WorkRef? Work { get; init; }
}

/// <summary>发现时已过滤的单项能力，后续调用仍由内核复核。</summary>
/// <param name="Name">全限定名称。</param>
/// <param name="Description">公开业务说明。</param>
/// <param name="InputSchema">实际输入契约。</param>
/// <param name="OutputSchema">实际输出契约。</param>
/// <param name="Version">提供者契约版本。</param>
/// <param name="Modes">当前主体可用的操作。</param>
/// <param name="Revision">发现时的根版本。</param>
/// <param name="Now">该根的逻辑时间。</param>
public sealed record CapabilityContract(string Name, string Description, string InputSchema,
    string OutputSchema, string Version, Access Modes, long Revision, TimeSpan Now);

/// <summary>不含运行身份的静态能力符号。</summary>
/// <param name="Name">全限定或本地名称。</param>
/// <param name="Version">要求匹配的提供者版本。</param>
public sealed record CapabilityRef(string Name, string Version = "1.0");

/// <summary>嵌套调用的前置失败策略。子处理器拒绝和协议故障始终向外传播。</summary>
public enum FailureMode
{
    /// <summary>事务前置失败拒绝根，查询前置失败抛出异常。</summary>
    Required,
    /// <summary>让调用者检查公开的前置失败回执。</summary>
    Optional
}

/// <summary>明确标记尚未解析的 JSON 参数文本，普通字符串始终作为字符串值编码。</summary>
/// <param name="Text">保留原始字段和数字词法以供严格验证。</param>
public sealed record JsonArguments(string Text);

/// <summary>只向已获读取授权的插件投影的状态描述。</summary>
/// <param name="Name">状态全名。</param>
/// <param name="Version">契约版本。</param>
/// <param name="Description">可读说明。</param>
/// <param name="Schema">写入与初值共用的契约。</param>
public sealed record StateContract(string Name, string Version, string Description, string Schema);

/// <summary>局部状态符号。初值在声明时封存，不持有运行时句柄或可变初始对象。</summary>
/// <typeparam name="T">固定的业务契约。</typeparam>
public sealed class StateRef<T>
{
    internal StateRef(string name, T initial, string description, double? min, double? max, bool nullable)
    {
        Name = name;
        Description = description;
        Codec = new(nullable, description, min, max);
        Initial = Codec.Encode(initial);
    }

    /// <summary>当前插件内唯一的状态名。</summary>
    public string Name { get; }
    internal string Description { get; }
    internal ContractCodec<T> Codec { get; }
    internal EncodedValue Initial { get; }
}

/// <summary>定义不依赖具体运行实例的状态符号。</summary>
public static class StateRef
{
    /// <summary>立即编码初值，调用者后续修改对象不会污染任何实例。</summary>
    /// <typeparam name="T">可安全往返的标量或具体记录。</typeparam>
    /// <param name="name">本地名。</param>
    /// <param name="initial">合规初值。</param>
    /// <param name="description">状态说明。</param>
    /// <param name="min">可选数值下界。</param>
    /// <param name="max">可选数值上界。</param>
    /// <param name="nullable">是否允许显式空值。</param>
    /// <returns>仅保存符号与不可变契约声明。</returns>
    public static StateRef<T> Define<T>(string name, T initial, string description = "", double? min = null,
        double? max = null, bool nullable = false) => new(name, initial, description, min, max, nullable);
}
