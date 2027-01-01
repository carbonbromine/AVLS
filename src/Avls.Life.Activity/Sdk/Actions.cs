// ============================================================================
// 模块分层：Domain / Plugin Layer - Activity（Avls.Life.Activity）
// 文件职责：在装配时冻结动作清单和强类型桥接，禁止从请求选择类型或传入业务回调。
// ============================================================================

using System.Text.Json.Nodes;
using Avls.Framework;

namespace Avls.Life.Activity;

/// <summary>单种模式对手部的完整要求，枚举表示避免重复申请同一部位。</summary>
public enum Hands
{
    /// <summary>不占用手部。</summary>
    None,
    /// <summary>仅左手。</summary>
    Left,
    /// <summary>仅右手。</summary>
    Right,
    /// <summary>固定先尝试左手。</summary>
    Either,
    /// <summary>必须同时取得两只手。</summary>
    Both
}

/// <summary>受信的投入模式，偏好由清单顺序决定。</summary>
/// <param name="Name">提供方识别的模式名。</param>
/// <param name="Minimum">完整投入所需的最低非负认知点。</param>
/// <param name="Ideal">补量上限，不得小于最低值。</param>
/// <param name="Hands">手部互斥条件。</param>
/// <param name="Awake">要求清醒时为真。</param>
/// <param name="Swallow">要求可吞咽时为真。</param>
/// <param name="Screen">要求屏幕可见时为真。</param>
/// <param name="Interruptible">能否被获准的高优先级活动临时打断。</param>
/// <param name="AutoResume">失去投入后能否自动复核恢复。</param>
public sealed record Mode(string Name, int Minimum, int Ideal, Hands Hands = Hands.None,
    bool Awake = false, bool Swallow = false, bool Screen = false, bool Interruptible = true, bool AutoResume = true);

/// <summary>对已返回的业务结果分类，未登记的码始终需要核对。</summary>
public enum Effect
{
    /// <summary>业务效果已完成。</summary>
    Done,
    /// <summary>需持续提供投入的会话。</summary>
    Running,
    /// <summary>被动等待业务所有者确认。</summary>
    Accepted,
    /// <summary>未成功，必须重新选择。</summary>
    Choose
}

/// <summary>把提供方明确的业务码转换为步骤语义。</summary>
/// <param name="Code">区分大小写的业务码。</param>
/// <param name="Effect">对应的业务阶段。</param>
public sealed record ResultRule(string Code, Effect Effect);

/// <summary>提供者随插件交付的静态配置，路径只允许固定属性名。</summary>
/// <remarks>启动和核对使用相同返回契约。清单不含可执行委托，优先级与保护字段均不得由请求改写。</remarks>
/// <param name="Key">全局唯一动作键。</param>
/// <param name="Command">导出的完整能力名。</param>
/// <param name="Modes">一至四项，首项为首选。</param>
/// <param name="Rules">业务状态解释表。</param>
/// <param name="Priority">受信排序值，越高越优先。</param>
/// <param name="TargetField">静态选择的对象字段，无对象时为空。</param>
/// <param name="FeeField">由授权注入金额的字段，不收费时为空。</param>
/// <param name="KeyField">由程序注入长整型尝试键的字段。</param>
/// <param name="StatusPath">状态字符串路径。</param>
/// <param name="IdPath">回执或会话编号路径，无编号时为空。</param>
/// <param name="Outputs">允许提取的至多两个标量路径。</param>
/// <param name="Inputs">允许绑定标量的目标字段。</param>
/// <param name="CheckQuery">同一业务方按尝试键核对的查询，可省略。</param>
/// <param name="Controllers">允许使用的控制者子集，空值表示全部已装配控制者。</param>
/// <param name="Version">业务插件精确版本。</param>
public sealed record ActionSpec(string Key, string Command, Mode[] Modes, ResultRule[] Rules, int Priority = 0,
    string? TargetField = null, string? FeeField = null, string KeyField = "operationKey",
    string StatusPath = "status", string? IdPath = null, string[]? Outputs = null, string[]? Inputs = null,
    string? CheckQuery = null, string[]? Controllers = null, string Version = "1.0")
{
    /// <summary>由同一业务提供者实现的主动结束入口。只接受会话号和原尝试键。</summary>
    /// <value>提供者内的本地命令名。缺省时即使可让出容量，也不能要求放弃已开始的业务。</value>
    public string? InterruptCommand { get; init; }
}

/// <summary>已经冻结的动作定义。只有 SDK 可建立桥接，业务作者提供普通传输类型。</summary>
/// <remarks>输入和结果在装配时按结构核对。运行中只使用清单内的名称与版本，不接受调用者指定类型。</remarks>
public sealed class ActionBinding
{
    internal ActionSpec Spec { get; }
    internal IContract Contract { get; }
    internal string Provider => Spec.Command[..Spec.Command.LastIndexOf('.')];
    internal bool Continuous => Spec.Rules.Any(r => r.Effect == Effect.Running);

    private ActionBinding(ActionSpec spec, IContract contract)
    {
        Spec = spec with
        {
            Modes = [.. spec.Modes], Rules = [.. spec.Rules], Outputs = [.. spec.Outputs ?? []],
            Inputs = [.. spec.Inputs ?? []], Controllers = spec.Controllers?.ToArray()
        };
        Contract = contract;
        Arguments.Validate(Spec);
    }

    /// <summary>复制配置并绑定可信输入和结果类型。</summary>
    /// <typeparam name="TArgs">与命令外层参数逐字段一致的具体记录。</typeparam>
    /// <typeparam name="TResult">与业务结果线上结构一致的记录，无需访问提供方私有类型。</typeparam>
    /// <param name="spec">提供方动作清单项。</param>
    /// <returns>可交给多个独立运行实例的只读配置。</returns>
    /// <exception cref="ArgumentException">资源、字段或结果解释配置不合法。</exception>
    public static ActionBinding For<TArgs, TResult>(ActionSpec spec) =>
        new(spec, new TypedContract<TArgs, TResult>());

    /// <summary>只有两种协议边界需要保留泛型，外部不能实现该桥接。</summary>
    internal interface IContract
    {
        void Require(PluginBuilder builder, ActionSpec spec);
        JsonArguments? Prepare(JsonObject args, IReadOnlyList<string> unresolved);
    }

    /// <summary>核对只接受原尝试键，不能借此更换选择或再次收费。</summary>
    private sealed record Lookup(long OperationKey);

    /// <summary>泛型只用于装配检查和输入预检。执行业务与核对都使用统一的版本化调用入口。</summary>
    private sealed class TypedContract<TArgs, TResult> : IContract
    {
        void IContract.Require(PluginBuilder builder, ActionSpec spec)
        {
            builder.RequireCommand<TArgs, TResult>(spec.Command, Access.Invoke, spec.Version);
            if (spec.CheckQuery is { } query) builder.RequireQuery<Lookup, TResult>(query, spec.Version);
        }

        JsonArguments? IContract.Prepare(JsonObject args, IReadOnlyList<string> unresolved) =>
            Arguments.Prepare<TArgs>(args, unresolved);
    }
}
