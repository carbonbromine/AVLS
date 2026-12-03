// ============================================================================
// 模块分层：A1 - 生活活动只读视图 (Avls.Life.Core.Activities)
// 文件职责：从同一个运行时快照呈现客观情境、执行关联和独立恢复意图。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Operations;
using Avls.Life.Core.Common;
using Avls.Life.Core.Intentions;

namespace Avls.Life.Core.Activities;

/// <summary>一条领域活动与真实内核任务的关联，不复制任务的有效执行数据。</summary>
/// <param name="Activity">领域活动快照。</param>
/// <param name="Operation">真实任务标识。</param>
public sealed record ActivityOperationLink(ActivityState Activity, OperationId Operation);

/// <summary>单一已提交版本的领域视图；焦点由账本派生，不保存第二份权威字段。</summary>
/// <param name="Revision">查询对应的运行时全局版本。</param>
/// <param name="Now">查询版本的当前逻辑时刻。</param>
/// <param name="Place">客观地点，未初始化时为空。</param>
/// <param name="Contexts">与任务生命周期无关的客观情境。</param>
/// <param name="Activities">领域活动与任务关联。</param>
/// <param name="Recoveries">独立且尚保留的领域恢复意图。</param>
/// <param name="Foreground">当前前景活动，由唯一前景持有量导出。</param>
public sealed record LifeActivityView(long Revision, DateTimeOffset Now, string? Place,
    ImmutableArray<ContextState> Contexts, ImmutableArray<ActivityOperationLink> Activities,
    ImmutableArray<ResumeIntention> Recoveries, ActivityId? Foreground);
