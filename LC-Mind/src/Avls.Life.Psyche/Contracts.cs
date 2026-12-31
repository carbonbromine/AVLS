// ============================================================================
// 模块分层：Plugin / 心理插件公开契约（Avls.Life.Psyche）
// 文件职责：限定主观参数、观察输入和仅限监督者的私有投影，公开线索使用独立 SDK。
// ============================================================================

namespace Avls.Life.Psyche;

/// <summary>一个角色对某项未完成承诺的私有评价，三个分值均取零至一百。</summary>
/// <param name="Importance">主观重要性。</param>
/// <param name="Uncertainty">对工作内容的不确定感。</param>
/// <param name="Confidence">完成承诺的主观把握。</param>
/// <param name="EstimateMinutes">上一次认为还需投入的正整数分钟。</param>
public sealed record PsycheProfile(int Importance, int Uncertainty, int Confidence, int EstimateMinutes);

/// <summary>按角色绑定一个承诺实例，权限均在装配时明确给出。</summary>
/// <param name="Source">可投递观察和触发可选反馈核验的事实来源插件。</param>
/// <param name="Supervisor">唯一允许查询私有感受的监督主体。</param>
/// <param name="Instance">本角色当前跟踪的承诺实例。</param>
/// <param name="Profile">本地评价参数，由当前实现独立持有。</param>
/// <param name="CueReader">独立授予的线索读者，缺省不公开。</param>
/// <param name="ResultAlias">可选的已授权结果别名。缺省不要求装配认知插件。</param>
/// <param name="AllowDerived">仅在获准派生披露时允许临时反馈影响对外线索。</param>
/// <param name="NotifyRecall">私有回想产生有效线索后通知受信动机插件。</param>
/// <param name="AutoRecall">允许根据基础压力预测一次回想。关闭时只响应外部变化。</param>
/// <param name="CueLifetimeTicks">线索有效的模拟刻度数，同时受目标截止约束。</param>
/// <param name="CueAdministrator">可选的宿主主体。只能永久停用当前绑定的线索披露，不能授予新权。</param>
public sealed record PsycheOptions(string Source, string Supervisor, string Instance, PsycheProfile Profile,
    string? CueReader = null, string? ResultAlias = null, bool AllowDerived = false, bool NotifyRecall = false,
    bool AutoRecall = false, long CueLifetimeTicks = TimeSpan.TicksPerMinute, string? CueAdministrator = null);

/// <summary>事实拥有者投递的一次局部变化。不能指定压力、关注分数或执行动作。</summary>
/// <param name="Sequence">当前来源的单调递增序号。</param>
/// <param name="Instance">必须与绑定的实例一致。</param>
/// <param name="Until">目标截止的绝对模拟刻度，用于强制关闭过期线索。</param>
/// <param name="Hint">瞬时线索强度，取零至一百。</param>
/// <param name="Attraction">当前活动吸引力，取零至一百。</param>
/// <param name="ClockSeen">这一次是否真正注意到了剩余时间。</param>
/// <param name="EstimateFloor">新事实揭示的最低估时分钟，零表示没有新增信息。</param>
/// <param name="Active">承诺是否仍未完成。关闭时取消私有提醒并作废线索。</param>
public sealed record PsycheInput(long Sequence, string Instance, long Until, int Hint, int Attraction,
    bool ClockSeen, int EstimateFloor = 0, bool Active = true);

/// <summary>只供受信监督者复盘的私有感受。普通线索读者不能使用此入口。</summary>
/// <param name="Sequence">最近的来源序号。</param>
/// <param name="Baseline">按模拟时间折算后的基础压力。</param>
/// <param name="Pressure">扣除仍有效的临时缓解后的私有压力。</param>
/// <param name="Attention">当前关注分值，不代表核心注意力权限。</param>
/// <param name="Focused">最近一次实际检查后是否处于关注状态。</param>
/// <param name="Relief">当前仍被许可的缓解贡献。</param>
/// <param name="RecallAt">当前有效回想预约的模拟刻度，缺省表示无预约。</param>
/// <param name="Recalls">实际完成的自主回想次数。</param>
public sealed record PsycheView(long Sequence, double Baseline, double Pressure, double Attention, bool Focused,
    double Relief, long? RecallAt, long Recalls);
