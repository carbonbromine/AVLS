// ============================================================================
// 模块分层：Domain / Mind（Avls.Life.Mind）
// 文件职责：定义可见投影、冻结选择与回忆的边界，载荷不得提供可执行委托或调用身份。
// ============================================================================

using Avls.Framework;

namespace Avls.Life.Mind;

/// <summary>由装配方签发的一条感知线路，实例内按提供者与主题区分。</summary>
/// <param name="Source">获准送入本主题的插件名，实际来源仍取直接调用帧。</param>
/// <param name="Topic">独立维护版本和关注状态的短主题。</param>
/// <param name="Ceiling">允许的最高显著度，范围一至一百。</param>
/// <param name="Keys">允许联想到的机会类别，空表仅能传递体验。</param>
/// <param name="UntilReplaced">是否允许提供者在对象变化的同根主动撤回证据，替代固定时长。</param>
/// <param name="AllowsTone">是否允许附带本人直接感到的舒适或不适，强度受本条显著度限制。</param>
/// <param name="Metric">本线路唯一准许表达的可感知量。没有声明时不得附带现值、预计变化或个人结算。</param>
/// <param name="AllowsDuration">允许仅给出预计耗时。此项不能授权计量或收益。</param>
public sealed record SensePort(string Source, string Topic, int Ceiling, string[] Keys, bool UntilReplaced = false,
    bool AllowsTone = false, string? Metric = null, bool AllowsDuration = false)
{
    /// <summary>每位居民可装配的普通感知线路上限。</summary>
    public const int MaxGeneral = 32;

    /// <summary>每位居民可装配的个人感知线路上限，与普通线路分开计数。</summary>
    public const int MaxPersonal = 7;

    /// <summary>本人可能先后注意到的外部主题总数，供感知与记忆共用。</summary>
    public const int MaxPerMind = MaxGeneral + MaxPersonal;

    /// <summary>该主题的各做法是否共用唯一业务位置。暂时保留旧进度时，不能在同一位置另开一份。</summary>
    /// <value>只改变当下能提出的做法。业务提供者始终负责重新检查容量。</value>
    public bool RetainsSlot { get; init; }

    /// <summary>该线路是否固定对应一位可被辨认的人。仅允许投递本人可知的交往依据。</summary>
    public bool Personal { get; init; }
}

/// <summary>角色能够想到的一种做法。只有短语进入语言层。</summary>
/// <param name="Key">端口许可的机会类别，不是运行时能力名。</param>
/// <param name="Target">提供者能重新验证的局部目标，最长四十八位短标识。</param>
/// <param name="Phrase">不含参数的肯定式自然语言短语。</param>
/// <param name="Prepares">根据当事人可知条件，这种做法可能为同一端口的哪一类机会做准备。没有目标或授权。</param>
/// <param name="Repeatable">是否适合预想多次投入。每次仍须重新感知、选择和核对。</param>
/// <param name="Estimate">本人能知道的预期变化与投入。报价没有成果语义，未知时留空。</param>
public sealed record Possibility(string Key, string Target, string Phrase, string? Prepares = null, bool Repeatable = false,
    ActionEstimate? Estimate = null)
{
    /// <summary>仅适用于本人须报一个确切数量的机会。一般发言留空。</summary>
    public QuantityInput? Quantity { get; init; }
}

/// <summary>一次最小主观投影。不得夹带调试数据、未读正文或未来结局。</summary>
/// <param name="Topic">已装配的主题。</param>
/// <param name="Version">来源在本主题的单调正版本，撤回也须递增。</param>
/// <param name="Text">至多一百六十个字符的感受，撤回时为空串。</param>
/// <param name="Salience">一至上限之间的显著度，零表示撤回。</param>
/// <param name="Lifetime">从真实送达起有效的逻辑刻度，至多七日。撤回时为零，获准持续投影可指定 UntilChanged。</param>
/// <param name="Options">当前可想到的做法，最多四种。撤回必须清空。</param>
/// <param name="Tone">直接感受的好坏，负数表示不适。默认中性，不能指定情绪、需要或行动。</param>
/// <param name="Measure">附在同一版信号上的可见量和可选的本人变动凭据。撤回时必须留空。</param>
/// <param name="Person">有授权时可指明个人线索。撤回时必须为空。</param>
public sealed record Impression(string Topic, long Version, string Text, int Salience, long Lifetime,
    Possibility[] Options, int Tone = 0, VisibleMeasure? Measure = null,
    PersonCue? Person = null);

/// <summary>向 Mind 送达感知的线上包络，供提供者装配期结构验证。</summary>
/// <param name="Item">提供者已完成隐私筛选的投影。</param>
public sealed record Delivery(Impression Item);

/// <summary>封装感知的唯一投递目标，调用者始终是当前插件。</summary>
public static class Perception
{
    /// <summary>仅供承诺在变更同根更新或撤回的提供者使用。不会延长两分钟的决定窗口。</summary>
    public const long UntilChanged = long.MaxValue;

    /// <summary>要求感知入口和返回契约在装配时匹配。</summary>
    /// <param name="builder">本地声明作用域，不授予调用权限。</param>
    public static void RequireMind(this PluginBuilder builder) => builder.RequireCommand<Delivery, bool>("lc.mind.notice");

    /// <summary>在事实的同一根提交主观投影，失配时阻止事实单独发布。</summary>
    /// <param name="ctx">拥有当前业务事实的事务帧。</param>
    /// <param name="item">符合端口限制的新版本。</param>
    /// <exception cref="InvalidOperationException">提供者投递无效、越权或过时证据。</exception>
    public static void Convey(this PluginTransactionContext ctx, Impression item)
    {
        var result = ctx.Invoke(new("lc.mind.notice"), new Delivery(item));
        if (!result.HasResult || !result.Result.GetBoolean()) throw new InvalidOperationException("感知投递未获接纳。");
    }
}

/// <summary>只给受信适配器的观察。模型本身只接收叙述。</summary>
/// <param name="Turn">用于回送的单调窗口编号。零表示没有有效窗口。</param>
/// <param name="Text">主观自然语言，窗口无效时为空。</param>
/// <param name="Verifying">由真正展示的澄清对象决定是否需要核对，受信驱动只把文字传给角色。</param>
/// <param name="Preference">历史样例的自然语言倾向。当前协议固定为空，通过 Watching 区分在办表态。</param>
public sealed record Observation(long Turn, string Text, bool Verifying = false,
    string? Preference = null)
{
    /// <summary>在办窗口只允许回应当前活动。即使没有任何程序偏好，也要向本人征求决定。</summary>
    /// <value>由窗口类型确定。旧档通过 Preference 标识。</value>
    public bool Watching { get; init; }

    /// <summary>本次允许暂时离开并保留进度。即使本人更倾向继续，这个选项仍可能有效。</summary>
    /// <value>只影响角色当次可以看见的取舍，不能代替实际提交时的权限检查。</value>
    public bool CanPause { get; init; }
}

/// <summary>本次注意范围内的一项机会，供 DM 与静态映射交叉验证。</summary>
/// <param name="Source">真实提供者。</param>
/// <param name="Topic">角色本轮注意到的主题。</param>
/// <param name="Version">提供者局部版本。</param>
/// <param name="Until">此机会的排他失效端点。</param>
/// <param name="Option">不可由模型补写的目标与短语。</param>
public sealed record Grounding(string Source, string Topic, long Version, long Until, Possibility Option);

/// <summary>仅供 DM 一次性消费的选择依据。确认内容与角色原话在同一个窗口内冻结。</summary>
/// <param name="Items">只包含展示过并仍然有效的机会。</param>
/// <param name="Confirmation">上轮提出、本轮确实展示并仍可明确确认的唯一候选，否则为空。</param>
/// <param name="Words">上一轮角色明确引用的原话，语义模型没有填入此字段的渠道。</param>
/// <param name="Later">确认时只登记以后再考虑的打算，不能建立活动。</param>
/// <param name="Reminder">本轮实际展示的一条待办打算的创建轮号，零表示未展示。</param>
/// <param name="Follow">本轮明确展示并获原版本复核的后续打算，只用于成功后的提醒。</param>
public sealed record Focus(Grounding[] Items, Grounding? Confirmation = null, string? Words = null,
    bool Later = false, long Reminder = 0, Grounding? Follow = null)
{
    /// <summary>单项机制下本轮重新看见的旧机会。选择它只能接续原尝试，不能启动副本。</summary>
    /// <value>未进入焦点、同名歧义或版本已换时为空。</value>
    public Grounding? Resumable { get; init; }

    /// <summary>多项机制下本轮确实想起、进入焦点且唯一可辨的原机会。只有明确列出的项可以接回或放弃。</summary>
    /// <value>空引用表示使用旧单项契约。空数组表示眼下没有可选的旧机会。</value>
    public Grounding[]? Returns { get; init; }
}

/// <summary>供编排方在等待独立语义服务前只读核对的窗口，零号没有有效内容。</summary>
/// <param name="Turn">本次可用窗口编号。</param>
/// <param name="Focus">仅供编排方映射本地序号，不交给语言服务。</param>
public sealed record Preview(long Turn, Focus Focus);

/// <summary>一个需要角色再次决定的建议，最多保留到紧接的一轮。</summary>
/// <param name="Item">必须来自原窗口的做法。</param>
/// <param name="Original">角色原句。为空时沿用本地澄清的原始问题。</param>
/// <param name="Words">从原句提取的明确引语，不允许模型代写。</param>
/// <param name="Later">本次只询问是否在以后重新考虑。</param>
/// <param name="Follow">若明确有序，第一项完成后再提醒的另一项。没有第二次授权。</param>
public sealed record Suggestion(Grounding Item, string Original, string? Words, bool Later, Grounding? Follow = null);

/// <summary>已核对终态的个人尝试。只在编排者与认知层之间传递，不进入长期存储。</summary>
/// <param name="Item">本次真正选择的对象，用于清除对应打算。</param>
/// <param name="Succeeded">同一步骤得到可信完成证据。</param>
/// <param name="Reconsider">未完成时是否允许形成提醒，含正文的尝试不保留。</param>
/// <param name="Follow">第一项完成后允许留下的意愿，不能继承执行资格。</param>
/// <param name="Attempted">DM 已核实存在实际尝试。未取得资源或未启动不能据此学习做法成败。</param>
/// <param name="OperationKey">已经与交接核对的真实尝试键。只供匹配个人变动，未尝试时为零。</param>
/// <param name="Voluntary">本人主动中断且提供者已按原键核准。不能据此学习失败。</param>
public sealed record PersonalResult(Grounding Item, bool Succeeded, bool Reconsider, Grounding? Follow = null,
    bool Attempted = false, long OperationKey = 0, bool Voluntary = false);

/// <summary>自身结果与原感知主题的联系。只用于联想，没有执行参数。</summary>
/// <param name="Source">曾经感知到相关机会的来源。</param>
/// <param name="Topic">用于检索的主题。</param>
/// <param name="Succeeded">当时是否确实完成。</param>
/// <param name="Phrase">当时见过的自然语言做法，供回想时区分同一主题内的个人结果。</param>
public sealed record ResultCue(string Source, string Topic, bool Succeeded, string Phrase = "");

/// <summary>从当轮明确可见的主题构造的一次性回想线索，不携带动作权限。</summary>
/// <param name="Source">原感知来源。</param>
/// <param name="Topic">当时可以联想到的感知主题。</param>
/// <param name="Phrase">本人想回顾的具体做法，只在个人结果间作区分。</param>
public sealed record RecallSubject(string Source, string Topic, string Phrase);

/// <summary>可进入记忆的经历，不携带目标、动作或授权。</summary>
/// <param name="Source">观察来源或自身反馈。</param>
/// <param name="Topic">来源内独立的联想主题。</param>
/// <param name="Version">来源和主题内唯一的正版本。</param>
/// <param name="Text">当时实际注意到的文字。</param>
/// <param name="Salience">当时显著度，决定保持强度。</param>
/// <param name="At">真正进入注意的逻辑时刻。</param>
/// <param name="Result">经过核对的个人尝试，感知和一般反馈没有此字段。</param>
public sealed record Experience(string Source, string Topic, long Version, string Text, int Salience, long At,
    ResultCue? Result = null);

/// <summary>在一个根内联想并写入经历的输入包络。</summary>
/// <param name="Present">本轮看见的有限片段，用于排除完全相同的经历。</param>
/// <param name="Deliberate">角色主动回想时允许跨主题唤回。</param>
/// <param name="Subject">明确回想某件事时只选其来源与结果，空表示普通或宽泛回忆。</param>
public sealed record Association(Experience[] Present, bool Deliberate, RecallSubject? Subject = null);

/// <summary>有来源的长期印象，保留首次经历及最后一次独立印证的时间。</summary>
/// <param name="First">初次观察的原文与来源。</param>
/// <param name="LastAt">最近一次间隔充分的新版本印证。</param>
/// <param name="LastVersion">最近一次印证的局部版本。</param>
/// <param name="Strength">独立印证次数，饱和上限为八。</param>
/// <param name="Changed">后来是否确实注意过同主题的不同描述。</param>
/// <param name="RecalledAt">最近一次唤回时刻，负一表示从未唤回。只防止反复占据注意，不延长保持期。</param>
public sealed record LastingImpression(Experience First, long LastAt, long LastVersion, int Strength, bool Changed,
    long RecalledAt = -1);

/// <summary>交还给 Mind 的历史片段，不能直接变成现时证据。</summary>
/// <param name="Past">按相关度排序的至多两项经历。</param>
/// <param name="Distant">至多一条较早的长期印象，不重复近期经历。</param>
public sealed record Recollection(Experience[] Past, LastingImpression? Distant = null);
