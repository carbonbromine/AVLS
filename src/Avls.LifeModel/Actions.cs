// ============================================================================
// 模块分层：Domain - 行动契约（Avls.LifeModel）
// 文件职责：约定插件如何提出机会、结算行动及传递刺激。模型无法指定提供者、成本、时长或效果。
// ============================================================================

namespace Avls.LifeModel;

/// <summary>描述一次尝试。三个字段一起匹配当前机会，不接受插件名、身份或可执行表达式。</summary>
/// <param name="Verb">已登记的动作，例如 search、take、use。</param>
/// <param name="Target">种类、可见实例或目的地，按动作解释。</param>
/// <param name="Where">容器或对方的标识，无需时为空串。</param>
public sealed record Act(string Verb, string Target = "", string Where = "");

/// <summary>将公开容器标识转成中文称呼。搜索记录与规划按稳定标识匹配，不解析显示文字。</summary>
public static class ContainerNames
{
    /// <summary>供当事人的体验、行动标题和提示词共用同一份命名。</summary>
    /// <param name="key">地点范围内的容器类别，不含所有者后缀。</param>
    /// <returns>内置容器的本地称呼，其他类别保留原标识。</returns>
    public static string Display(string key) => key switch
    {
        "cabinet" => "公共柜", "box" => "家中药箱", "bag" => "背包", "worn" => "身上", "hand" => "手上", _ => key
    };
}

/// <summary>同一种行动占用注意力的方式。核心按占用方式判断中断，无需认识每一种业务动词。</summary>
public enum ActivityMode
{
    /// <summary>已投入的一步先完成，新注意事项等到结算。</summary>
    Atomic,
    /// <summary>可以被强刺激打断的放松活动。</summary>
    Relaxed,
    /// <summary>需要专注，弱刺激不容易察觉，强刺激仍可打断。</summary>
    Focused,
    /// <summary>睡眠期间屏蔽一般刺激，醒来后重新感知。</summary>
    Asleep
}

/// <summary>行动提供者向当事人公开的一步。用途只用来规划，成功与否在结束时判定。</summary>
/// <param name="Act">当前可尝试的准确参数。</param>
/// <param name="Title">当事人能读懂的描述，不透露未发现的结果。</param>
/// <param name="Minutes">占用前台活动的正分钟数。</param>
/// <param name="Purpose">行动可能满足的需要，相同用途的不同物件可以互相替代。</param>
/// <param name="Cents">公开报价，单位分。没有报价时为零。</param>
/// <param name="Mode">这段时间如何占用人物，默认为完成后再选择。</param>
public sealed record Offer(Act Act, string Title, int Minutes, string Purpose, int Cents = 0,
    ActivityMode Mode = ActivityMode.Atomic);

/// <summary>未经感知筛选的结构化刺激，不携带私有诊断、命令或任意旁白。</summary>
/// <param name="Kind">刺激类别，由感知词典决定说法。</param>
/// <param name="Strength">显著度，零至一百。</param>
/// <param name="Subject">可见物名、地名或交互者名称。</param>
/// <param name="Value">计数、金额或以十分之一度计的仪表读数，按类别解释。</param>
/// <param name="Topic">召回线索，例如物件用途。</param>
/// <param name="Where">本人已经接触过的位置或对方的称呼。搜索结果保留与 Act.Where 一致的容器标识。</param>
/// <param name="Reference">已知对象标识。搜寻时指目标种类，使用、存放和借还时指本人接触的实例。</param>
public sealed record Signal(string Kind, int Strength, string Subject = "", int Value = 0,
    string Topic = "", string Where = "", string Reference = "");

/// <summary>一次活动结算在当前事务内的暂定结果。失败的尝试同样可以形成经历。</summary>
/// <param name="Cause">提供者刚刚登记的事实编号。</param>
/// <param name="Signals">交给当事人的刺激。未被发现的错误不得放在此处。</param>
/// <param name="Continue">允许在未唤醒时自动尝试下一单元，仍须重查机会。</param>
public sealed record Outcome(long Cause, Signal[] Signals, bool Continue = false);

/// <summary>查询某人机会的统一输入。只有生命周期插件可以代人物调用提供者。</summary>
/// <param name="Actor">来自受信调用帧的主体名。</param>
public sealed record ActorRef(string Actor);

/// <summary>活动到期后由核心发出的结算请求。仅在插件之间传递。</summary>
/// <param name="Actor">实际占用活动的人物。</param>
/// <param name="Act">开始时已核准的参数。</param>
/// <param name="Start">开始时的因果记录编号。</param>
public sealed record Attempt(string Actor, Act Act, long Start);

/// <summary>身体和注意力对具体业务的最小投影，业务无权读取病因。</summary>
/// <param name="Focus">可投入的专注能力，零至一百。</param>
/// <param name="Stability">保持准确的能力，零至一百。</param>
/// <param name="Cause">最近一次能力变化的审计编号，零表示初始条件。</param>
/// <param name="Distraction">近期最突出的分心来源，没有则为零。</param>
public sealed record Capacity(int Focus, int Stability, long Cause, long Distraction = 0);

/// <summary>受控仪器读数。只有数值可进入感知，依据编号只用于审计。</summary>
/// <param name="Tenths">以十分之一度计的显示值。</param>
/// <param name="Cause">最近一次病程分段的依据，零表示仍处在初始分段。</param>
public sealed record Reading(int Tenths, long Cause);
