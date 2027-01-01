// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：定义可装配的需要、关联与气质，分离角色自然语言、受信侧诊断和实际业务权限。
// ============================================================================

using System.Text.Json.Serialization;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

/// <summary>一个角色的认知倾向。顺序不影响竞争结果，装配时复制并校验。</summary>
/// <param name="Needs">至多八项需要，空表保留基础显著度与回顾策略。</param>
/// <param name="Links">至多六十四项已声明的关联。感受和机会可以分别关联多项需要。</param>
/// <param name="Breadth">在身体允许的范围内本人能兼顾的主题数，一至四。</param>
/// <param name="Persistence">继续关注前一焦点的倾向，零至三十。</param>
/// <param name="Reactivity">对经历的情感反应强度，零至一百。</param>
/// <param name="Planning">可选的自主目标、计划与学习策略。缺省时保持已有动机模式和旧档案结构。</param>
/// <param name="Criteria">可以独立判断是否达标的个人追求。只在启用规划后允许，未配置者保持定性评价。</param>
/// <param name="Engagement">可选的在办感知与中断策略。缺省时原有装配继续等待交接。</param>
/// <param name="Reflection">可选的自我校准策略，需要原尝试和在办感知。缺省时保持原判断与档案。</param>
/// <param name="Identity">可选的长期自我认识。须启用反思。省略时保留原有人设与估值。</param>
/// <param name="Formation">可选的价值自主形成机制。需要启用自我认识，初始没有习得原则。</param>
public sealed record RecordedProfile(Need[] Needs, NeedLink[] Links, int Breadth = 4,
    int Persistence = 15, int Reactivity = 75,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlanningPolicy? Planning = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GoalCriterion[]? Criteria = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EngagementPolicy? Engagement = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReflectionPolicy? Reflection = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IdentityPolicy? Identity = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FormationPolicy? Formation = null)
    : MindProfile(Needs, Links, Breadth, Persistence, Reactivity)
{
    /// <summary>旧档案和没有提供个人倾向的装配所用的基础策略。</summary>
    /// <value>不改变原有观察文本或业务权限。</value>
    public new static RecordedProfile Baseline => new([], []);
}
