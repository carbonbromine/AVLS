// ============================================================================
// 模块分层：Domain / Plugin Layer - Mind（Avls.Life.Mind.Planning）
// 文件职责：定义认知问题的完成条件、可见材料、能力回调及只读诊断投影。
//           宿主决定装配与预算，能力只对授权输入给出答复，不持有活动执行权。
// ============================================================================

namespace Avls.Life.Mind.Planning;

/// <summary>仅接受装配方提供的类型化材料，供独立提案通路在派发时核验与求解。</summary>
public interface ISnapshotReasoner
{
    /// <summary>核实材料属于已登记主题的外部输入，禁止来源直接写入正式结论。</summary>
    bool AcceptsInput(string topic, string alias);

    /// <summary>按实际派发刻度和当前材料求解，不允许延时绑定或行为副作用。</summary>
    ReasonResult Evaluate(string topic, string subject, IReadOnlyList<Material> inputs, long now, long budget);
}

/// <summary>供宿主针对一个主题发起同步判断的最小接口。</summary>
/// <remarks>调用者只传已授权的当前证据。实现必须有界，回调不得保留宿主上下文或执行外部动作。</remarks>
public interface IReasoner
{
    /// <summary>在一次给定成本上限内尝试回答当前对象的问题。</summary>
    /// <remarks>可返回未决。调用方应先核验费用和状态，再考虑独立的动作授权。</remarks>
    /// <param name="topic">宿主核准的主题键，定义完成条件。</param>
    /// <param name="subject">本次材料所属的唯一对象标识。</param>
    /// <param name="evidence">允许投影给专业能力的当前证据。</param>
    /// <param name="budget">本次可用的非负成本单位。</param>
    /// <returns>包含解决状态、结论和该次实际调用成本的结果。</returns>
    ReasonResult Think(string topic, string subject, string evidence, long budget);
}

/// <summary>一次推理结束后提供给宿主的计算结果。</summary>
/// <remarks>结论不授予动作权限。异步业务与活动提交需要另外核实。</remarks>
/// <param name="Status">Resolved 表示满足目标，其他状态说明为何停止或需要选择。</param>
/// <param name="Conclusion">允许宿主使用的结论，未产生结论时为空串。</param>
/// <param name="Calls">本次实际尝试的绑定数，缓存命中可为零。</param>
/// <param name="Cost">本次累计成本单位，含已尝试但没有成功答复的调用。</param>
public sealed record ReasonResult(string Status, string Conclusion, int Calls, long Cost);

/// <summary>具备合格路径时对完整计划的首要排序准则。</summary>
public enum PlanPreference
{
    /// <summary>优先选取依据等级最高的路径，等级相同先比较成本。</summary>
    QualityFirst,
    /// <summary>优先选取总成本最低的路径，成本相同先比较等级。</summary>
    EconomyFirst,
    /// <summary>优先选取预计最早完成的路径，时刻相同先比较等级。</summary>
    DeadlineFirst
}
/// <summary>能力对本轮固定输入作出的答复类型。</summary>
public enum ReplyKind
{
    /// <summary>输出一份满足绑定契约的候选材料。</summary>
    Answer,
    /// <summary>要求补充已在装配时声明的材料，最多接受一次。</summary>
    Need,
    /// <summary>没有结论，可按剩余额度尝试其他路径。</summary>
    NoOpinion,
    /// <summary>给出明确反证，停止本次裁决并保留争议。</summary>
    Contrary
}

/// <summary>对某种材料的精确名称和最低依据等级的要求。</summary>
/// <param name="Key">区分大小写的非空契约键，最长 128 个代码单元。</param>
/// <param name="MinGrade">允许的最低等级，取 1 至 3，默认 1。</param>
public sealed record Requirement(string Key, int MinGrade = 1);

/// <summary>宿主为一个主题设定的完成条件与搜索约束。</summary>
/// <remarks>主题独立核验，规划器在装配时复制要求。更换策略须重新建立目录。</remarks>
/// <param name="Topic">主题唯一键，最长 128 个代码单元。</param>
/// <param name="Goal">最终结论键及最低等级，不能和附加要求重复。</param>
/// <param name="Required">须同时满足的其他材料，省略表示无附加要求，连同目标至多 16 项。</param>
/// <param name="Preference">合格路径比较规则，默认优先依据等级。</param>
/// <param name="Budget">每题成本上限，取 1 至 24，默认 24。</param>
/// <param name="DeadlineMs">相对问题起点的排他截止，取 1 至 10000 模拟毫秒，默认 10000。</param>
/// <param name="MaxRounds">最多答复轮次，取 1 至 4，默认 4。</param>
/// <param name="AllowTimeoutFallback">是否允许虚拟回包超时后重新规划，默认不改道。</param>
/// <param name="ObservationKey">单一观测的初始材料键，默认 observation。</param>
public sealed record TopicPolicy(
    string Topic, Requirement Goal, Requirement[]? Required = null,
    PlanPreference Preference = PlanPreference.QualityFirst, int Budget = 24,
    int DeadlineMs = 10_000, int MaxRounds = 4, bool AllowTimeoutFallback = false,
    string ObservationKey = "observation");

/// <summary>带对象、时效、等级与读权的候选材料。</summary>
/// <remarks>同键重复材料必须在内容、等级、时效和读者集合上等价，否则报告争议。</remarks>
/// <param name="Key">与能力输入或目标一致的材料契约键。</param>
/// <param name="Subject">所属对象，其他对象的材料不参与本题。</param>
/// <param name="Value">材料文本，UTF-8 编码至多 4096 字节。</param>
/// <param name="Grade">依据等级，取 1 至 3，默认 3。</param>
/// <param name="ExpiresAtMs">相对本题起点的排他失效时间，单位为模拟毫秒，默认整数上限。</param>
/// <param name="Readers">获准读取的能力标识集合，至多 128 项。省略表示不额外限制，空数组表示不允许能力读取。</param>
public sealed record Material(string Key, string Subject, string Value, int Grade = 3,
    int ExpiresAtMs = int.MaxValue, string[]? Readers = null);

/// <summary>某个能力在本轮开始时可读的已核实材料。</summary>
/// <remarks>同轮全部投影在第一项调用前固定，回调无法从投影看到同轮其他答复。</remarks>
/// <param name="Topic">当前批准的主题。</param>
/// <param name="Subject">本轮正在处理的唯一对象。</param>
/// <param name="Inputs">按材料键索引的只读文本，仅含满足等级、时效和读权要求的前置项。</param>
public sealed record Projection(string Topic, string Subject, IReadOnlyDictionary<string, string> Inputs);

/// <summary>一项只读能力的答复，按本轮输入统一归并。</summary>
/// <remarks>延迟只用于离线推演，不能推进宿主逻辑时间或触发真实异步请求。</remarks>
/// <param name="Value">答复文本，默认空串，UTF-8 编码至多 4096 字节。</param>
/// <param name="Kind">答复类别，默认提供材料。</param>
/// <param name="DelayMs">虚拟响应延迟，单位为非负模拟毫秒。同步绑定须为零。</param>
/// <param name="RequestedKey">仅 Need 可填，必须精确匹配绑定的可请求材料键。</param>
public sealed record PackageReply(string Value = "", ReplyKind Kind = ReplyKind.Answer,
    int DelayMs = 0, string? RequestedKey = null);

/// <summary>装配期登记的一项有界只读能力及其输入输出契约。</summary>
/// <remarks>回调必须无副作用且耗时可控。目录复制数组但保留委托引用，装配方负责闭包的可重入性。</remarks>
/// <param name="Id">主题内唯一标识，参与稳定排序和防止重复调用。</param>
/// <param name="Topic">已获准的主题，须在策略目录中存在。</param>
/// <param name="Output">允许产出的唯一材料键。</param>
/// <param name="Inputs">至多八个互异的必要输入，限定投影读取范围。</param>
/// <param name="Query">同步执行的确定性回调，只根据获准投影返回答复。</param>
/// <param name="Cost">一次尝试扣除的单位数，取 1 至 24，默认 1。</param>
/// <param name="Grade">该能力的输出等级上限，取 1 至 3，默认 3。</param>
/// <param name="MaxWaitMs">最大等待为 0 至 2000 模拟毫秒。默认 0 表示同步，正值仅供虚拟推演。</param>
/// <param name="Allowed">宿主是否允许选择本绑定，默认允许。</param>
/// <param name="OnNeed">仅在此前明确请求指定输入时激活，省略则没有此限制。</param>
/// <param name="MayRequest">批准本能力在 Need 中请求的材料键，省略表示无权提出补查。</param>
/// <param name="Readers">允许读取输出的能力标识，至多 128 项。省略则不额外限制，空数组拒绝全部能力读取。</param>
public sealed record Capability(
    string Id, string Topic, string Output, Requirement[] Inputs, Func<Projection, PackageReply> Query,
    int Cost = 1, int Grade = 3, int MaxWaitMs = 0, bool Allowed = true,
    string? OnNeed = null, string? MayRequest = null, string[]? Readers = null);

/// <summary>宿主复核一次答复轮次的简短记录。</summary>
/// <param name="StartMs">本轮相对问题起点的派发时刻，单位为模拟毫秒。</param>
/// <param name="EndMs">本轮封存时刻，计入本轮最长虚拟等待。</param>
/// <param name="Bindings">按派发顺序记录的能力标识，只供读取。</param>
/// <param name="Outcomes">与绑定逐项对应的答复类型或超时标记。</param>
/// <param name="Cost">本轮所有已派发能力的成本单位总和。</param>
public sealed record RoundReport(int StartMs, int EndMs, string[] Bindings, string[] Outcomes, int Cost);

/// <summary>向宿主说明一次离线计划的调用过程和停止条件。</summary>
/// <remarks>诊断不回传材料正文。宿主负责保护结果和绑定信息，调用方不得修改报告中的数组。</remarks>
/// <param name="Result">本题的结论与实际累计开销。</param>
/// <param name="Grade">完成时所有目标的最低等级，未完成为零。</param>
/// <param name="ElapsedMs">末次封存的相对模拟毫秒数，不代表处理器耗时。</param>
/// <param name="Checks">本题累计检查的目录候选数，至多 128 次。</param>
/// <param name="SearchLimited">搜索受限时为真，此时无法证明遍历了所有合法路径。</param>
/// <param name="Rounds">按时间排列的已执行轮次，未调包时为空。</param>
/// <param name="Notes">规划选择、续查和截断等诊断说明，按产生顺序记录。</param>
public sealed record PlanReport(ReasonResult Result, int Grade, int ElapsedMs, int Checks,
    bool SearchLimited, IReadOnlyList<RoundReport> Rounds, IReadOnlyList<string> Notes);
