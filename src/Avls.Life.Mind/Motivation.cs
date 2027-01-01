// ============================================================================
// 模块分层：Domain / Mind（Avls.Life.Mind）
// 文件职责：定义可装配的需要、关联与气质，分离角色自然语言、受信侧诊断和实际业务权限。
// ============================================================================

using System.Text.Json.Serialization;

namespace Avls.Life.Mind;

/// <summary>角色长期在乎的一件事。描述只供本人叙述，不能指定动作、目标或能力。</summary>
/// <param name="Key">在本角色内部唯一的短标识。</param>
/// <param name="Wish">本人希望达到的状态，使用可接在“我想”之后的短语。</param>
/// <param name="Importance">需要对本人的重要程度，一至一百。</param>
/// <param name="Initial">模拟开始时未得到满足的程度，零至一百。</param>
/// <param name="Rise">内在需要从零积累至满值所用的逻辑时长。留空表示不会自行增长。</param>
public sealed record Need(string Key, string Wish, int Importance, int Initial = 0, TimeSpan? Rise = null);

/// <summary>装配方描述某类感觉或某种在场机会对某项需要的意义。不能借关联增加可选做法。</summary>
/// <param name="Need">已声明的需要。</param>
/// <param name="Source">感知所来自的授权提供者。</param>
/// <param name="Topic">已装配的主题。</param>
/// <param name="Relevance">关联强度，一至一百。</param>
/// <param name="Option">为空时关联感受本身，实际注意到的不适会形成相应压力。指定时只关联此类机会。</param>
/// <param name="Relief">本人得到同一机会成功反馈时缓解的内在压力，零至一百。感受关联必须为零。</param>
public sealed record NeedLink(string Need, string Source, string Topic, int Relevance,
    string? Option = null, int Relief = 0);

/// <summary>一个角色的认知倾向。顺序不影响竞争结果，装配时复制并校验。</summary>
/// <param name="Needs">至多八项需要，空表保留基础显著度与回顾策略。</param>
/// <param name="Links">至多六十四项已声明的关联。感受和机会可以分别关联多项需要。</param>
/// <param name="Breadth">在身体允许的范围内本人能兼顾的主题数，一至四。</param>
/// <param name="Persistence">继续关注前一焦点的倾向，零至三十。</param>
/// <param name="Reactivity">对经历的情感反应强度，零至一百。</param>
public record MindProfile(Need[] Needs, NeedLink[] Links, int Breadth = 4, int Persistence = 15, int Reactivity = 75)
{
    /// <summary>在办感知的节律与容量。只决定何时有机会重新判断。</summary>
    /// <value>缺省时等待行动交接。参与状态由实际提供者决定。</value>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ActionAwareness? During { get; init; }

    /// <summary>不配置额外需要时仍受清醒、时效、感官和记忆限制。</summary>
    /// <value>每次返回独立配置。</value>
    public static MindProfile Baseline => new([], []);
}

/// <summary>手头有事时的观察节律。没有收益比较、建议或自动切换。</summary>
/// <param name="ReviewMinutes">定期留意进展的间隔，1 至 60 分钟。</param>
/// <param name="QuietSeconds">合并普通刺激的间隔，1 至 300 秒。</param>
/// <param name="Capacity">同时允许保留的投入数，0 至 4，提供者仍须明确支持。</param>
/// <param name="RemindMinutes">挂起后第一次想起的间隔，1 至 60 分钟。</param>
public sealed record ActionAwareness(int ReviewMinutes = 10, int QuietSeconds = 20, int Capacity = 3, int RemindMinutes = 5)
{
    /// <summary>所有提供者合计可保留的最大事务数。</summary>
    public const int Maximum = 4;
}

/// <summary>一项需要此刻的来源与竞争强度，仅提供给受信侧。</summary>
/// <param name="Key">本角色内部的需要标识。</param>
/// <param name="Internal">随逻辑时间积累、由已确认结果缓解的压力。</param>
/// <param name="Felt">本人真正注意过且仍在有效期内的感受压力。</param>
/// <param name="Strength">两者取高值后按重要性加权，范围零至一百。</param>
public sealed record NeedLevel(string Key, int Internal, int Felt, int Strength);

/// <summary>情感余波。不同维度从各自最近一次变化的时刻向中性恢复。</summary>
/// <param name="Valence">不快至愉快，负一百至一百。</param>
/// <param name="Arousal">激活程度，零至一百。</param>
/// <param name="Control">主观无力至有把握，负一百至一百。不会改变执行能力。</param>
public sealed record Affect(int Valence, int Arousal, int Control);

/// <summary>已入选主题的注意分解，不包含文字、目标或隐藏候选。</summary>
/// <param name="Source">焦点所在的感知来源。</param>
/// <param name="Topic">本轮选中的主题。</param>
/// <param name="Priority">优先类别，紧急、澄清、等待过久或常规。</param>
/// <param name="Salience">原始显著度。</param>
/// <param name="Interest">需要与主题或机会的关联贡献。</param>
/// <param name="Commitment">当前计划和到期打算的相关性。</param>
/// <param name="Continuity">近期注意惯性。</param>
/// <param name="Familiarity">重复暴露扣减的强度。</param>
/// <param name="History">该类个人结果对注意的短期影响。</param>
/// <param name="Emotion">情感余波对当前强刺激的偏向。</param>
/// <param name="Novelty">新鲜度与等待带来的补偿。</param>
public sealed record AttentionWeight(string Source, string Topic, string Priority, int Salience,
    int Interest, int Commitment, int Continuity, int Familiarity, int History, int Emotion, int Novelty)
{
    /// <summary>相同优先类别内的次序依据。</summary>
    /// <returns>所有贡献加总后扣除熟悉度。</returns>
    public int Score() => Salience + Interest + Commitment + Continuity - Familiarity + History + Emotion + Novelty;
}

/// <summary>最近一次真实开窗时的主观评价和焦点。未进入注意的主题没有事件明细。</summary>
/// <param name="Turn">开窗时的角色轮号。</param>
/// <param name="At">开窗的绝对逻辑刻度。</param>
/// <param name="Lead">主要动机，空串表示没有明显动机。</param>
/// <param name="Rival">与主导需要接近的另一动机，空串表示没有明显冲突。</param>
/// <param name="Needs">注意本轮刺激之后的压力。</param>
/// <param name="Feeling">本次评价后的主观情感。</param>
/// <param name="Width">选择本轮主题时可用的实际注意宽度。</param>
/// <param name="Selected">按本轮注意顺序排列的真实入选项。</param>
/// <param name="Voice">已经给角色的内心感受，自身不含动作权限。</param>
public sealed record MindMoment(long Turn, long At, string Lead, string Rival, NeedLevel[] Needs,
    Affect Feeling, int Width, AttentionWeight[] Selected, string Voice);

/// <summary>受信侧核验视图。当前投影只按逻辑时间计算，前一窗口保持原样。</summary>
/// <param name="At">本次查询的绝对逻辑刻度。</param>
/// <param name="Needs">当前的需要投影。</param>
/// <param name="Feeling">当前的情感余波。</param>
/// <param name="Last">最近真实注意的证据。开窗前或基础策略为空。</param>
public sealed record MindDynamics(long At, NeedLevel[] Needs, Affect Feeling, MindMoment? Last);
