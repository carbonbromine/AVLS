// ============================================================================
// 模块分层：Domain / Plugin Layer - Activity（Avls.Life.Activity）
// 文件职责：声明受信观察者和有限的行动记录，只携带关联标识、事件类别及逻辑时刻。
// ============================================================================

namespace Avls.Life.Activity;

/// <summary>单一受信观察者的白名单。装配时复制动作键，不增加控制、查询或业务账读取权限。</summary>
/// <param name="Reader">只读观察插件的完整名称。</param>
/// <param name="ActionKeys">允许观察的已装配动作键，不使用通配符。</param>
public sealed record FeedbackAccess(string Reader, string[] ActionKeys);

/// <summary>角色可观察的客观行动记录。具体内容、费用和感受仍须从各业务的合法渠道取得。</summary>
/// <param name="Seq">本窗口单调序号，从一开始，不复用活动版本。</param>
/// <param name="ActivityId">活动的完整编号，不随槽位复用。</param>
/// <param name="StepId">原步骤标识。</param>
/// <param name="OperationKey">原业务尝试编号。</param>
/// <param name="ActionKey">装配时允许观察的动作键。</param>
/// <param name="Kind">行动类别，不复制业务响应。</param>
/// <param name="OccurredAtTicks">实际参与区间起点或确认该事件的逻辑时刻。</param>
/// <param name="RecordedAtTicks">产生证据的逻辑时刻，可能晚于参与的起点。</param>
public sealed record ActionFact(long Seq, long ActivityId, string StepId, long OperationKey, string ActionKey,
    string Kind, long OccurredAtTicks, long RecordedAtTicks);

/// <summary>只读行动窗口。只在保留区间内保证可补读，消费状态由读者在自己的事务中保存。</summary>
/// <param name="FirstRetained">最早保留序号。空窗口为一。</param>
/// <param name="HighWater">已发出的最高序号。空窗口为零。</param>
/// <param name="Items">升序、连续、至多六十四条的可见记录副本。</param>
public sealed record FeedbackWindow(long FirstRetained, long HighWater, ActionFact[] Items)
{
    /// <summary>在同一份快照上分页，查询不确认消费。缺口须先由读者登记，再从最早保留项之前续读。</summary>
    /// <param name="after">上次已处理的序号。首次为零。</param>
    /// <param name="limit">每页一至六十四条。</param>
    /// <returns>越界返回 InvalidCursor，遗漏返回 Gap，两者均不移动游标。</returns>
    /// <exception cref="ArgumentOutOfRangeException">页长超出窗口大小。</exception>
    public FeedbackPage ReadAfter(long after, int limit)
    {
        if (limit is < 1 or > Capacity) throw new ArgumentOutOfRangeException(nameof(limit));
        if (after < 0 || after > HighWater) return new("InvalidCursor", after, []);
        if (after < FirstRetained - 1) return new("Gap", after, []);
        var page = Items.Where(x => x.Seq > after).Take(limit).ToArray();
        return new("Ok", page.LastOrDefault()?.Seq ?? after, page);
    }

    internal const int Capacity = 64;
}

/// <summary>由窗口副本计算的只读页，与读者的事务游标分开。</summary>
/// <param name="Status">读取结果，可能为 Ok、Gap 或 InvalidCursor。</param>
/// <param name="Next">本页最后一条的序号，没有处理项则保持原值。</param>
/// <param name="Items">仅包含本页记录。</param>
public sealed record FeedbackPage(string Status, long Next, ActionFact[] Items);
