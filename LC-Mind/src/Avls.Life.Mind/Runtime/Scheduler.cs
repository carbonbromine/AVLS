// ============================================================================
// 模块分层：Domain / Plugin Layer - Mind（Avls.Life.Mind.Runtime）
// 文件职责：维护单角色有界日程，处理同题合并、到期选择和失效清理。
//           只产生新日程快照，物理预约的创建、撤销与凭据由框架适配方维护。
// ============================================================================

namespace Avls.Life.Mind.Runtime;

/// <summary>描述一个角色和授权域中可合并或独立排期的事项。</summary>
/// <remarks>使用宿主定义的同一逻辑单位。分类、主题、对象和实例共同决定日程内的同一事项。</remarks>
/// <param name="Kind">Sense 表示感知，Bound 表示到期义务，Review 表示自由回顾。</param>
/// <param name="Topic">装配批准的问题主题，非空且最长 64 个代码单元。</param>
/// <param name="Subject">当前对象键，非空且最长 64 个代码单元。</param>
/// <param name="Evidence">当前可见证据，最长 256 个代码单元，可为空串。</param>
/// <param name="Due">允许派发的最早非负逻辑时刻。</param>
/// <param name="Until">排他失效时刻，必须晚于可派发起点。</param>
/// <param name="Version">事实或工作版本，初始为 1，旧值不得覆盖新值。</param>
/// <param name="Instance">事项实例键，非空且最长 64 个代码单元。默认值用于合并相同目标的持续变化。</param>
public sealed record Job(string Kind, string Topic, string Subject, string Evidence,
    long Due, long Until, long Version = 1, string Instance = "default");

/// <summary>一个角色当前可处理事项的内容快照。</summary>
/// <remarks>由 <see cref="Scheduler"/> 构造更新后的快照。物理预约另有凭据，不得把内容代次当作撤销权限。</remarks>
/// <param name="Jobs">各类尚未清理的事项，调用者按只读数组使用。</param>
/// <param name="Generation">每次内容实际变更时增加的代次，空日程从零开始。</param>
public sealed record Agenda(Job[] Jobs, long Generation)
{
    /// <summary>取得尚未登记事项的初始快照。</summary>
    /// <value>共享只读空日程，代次为零。</value>
    public static Agenda Empty { get; } = new([], 0);
}

/// <summary>对固定容量的日程执行纯函数变换。</summary>
/// <remarks>依赖显式时刻，扫描和复制受三类槽位总数限制。同一角色由宿主串行提交返回的快照。</remarks>
public static class Scheduler
{
    /// <summary>限制单角色各类排队槽位，普通 16 项、到期义务 8 项、回顾 8 项。</summary>
    /// <remarks>三类容量独立，普通变化不能挤掉必要核对。</remarks>
    public const int MaxOrdinary = 16, MaxBound = 8, MaxReviews = 8;

    /// <summary>扫描当前日程的最早派发条件。</summary>
    /// <remarks>不隐式读取时钟或移除已到期事项。</remarks>
    /// <param name="a">待考察的只读日程。</param>
    /// <returns>最小到期时刻，空日程返回空引用。</returns>
    public static long? Next(Agenda a)
    {
        long? next = null;
        foreach (var job in a.Jobs)
            if (!next.HasValue || job.Due < next) next = job.Due;
        return next;
    }

    /// <summary>按分类与事项身份接纳一个候选，或合并到现有事项。</summary>
    /// <remarks>同版异参拒收，同题合并只允许提早起点或缩短期限。调用方负责根据当前时刻清除过期项。</remarks>
    /// <param name="a">当前角色的原日程。</param>
    /// <param name="job">已核验来源与权限的候选工作。</param>
    /// <param name="status">接受为 Accepted，合并为 Merged。格式、旧版、冲突、容量失败分别为 Invalid、Stale、Conflict、Busy。</param>
    /// <returns>内容改变时返回新快照，拒收或内容未变时保留原快照。</returns>
    /// <exception cref="OverflowException">日程实际改变时内容代次已达到长整型上限。</exception>
    public static Agenda Enqueue(Agenda a, Job job, out string status)
    {
        // 1. 先核验类型、窗口和字段上限，非法项不能取得槽位或推进内容代次。
        status = "Invalid";
        if (job.Kind is not ("Sense" or "Bound" or "Review")
            || job.Due < 0 || job.Until <= job.Due || job.Version < 1
            || !Key(job.Topic) || !Key(job.Subject) || !Key(job.Instance)
            || job.Evidence is null || job.Evidence.Length > 256) return a;

        // 2. 分类型统计并先查同题，即使当前分区已满也能更新已有目标。
        int count = 0;
        for (int i = 0; i < a.Jobs.Length; ++i)
        {
            var old = a.Jobs[i];
            if (old.Kind != job.Kind) continue;
            count++;
            if (old.Topic != job.Topic || old.Subject != job.Subject || old.Instance != job.Instance) continue;
            if (old.Version > job.Version) { status = "Stale"; return a; }
            if (old.Version == job.Version && old.Evidence != job.Evidence)
            { status = "Conflict"; return a; }
            // 重投不能刷新期限。更新既有义务的时刻须显式撤销旧条件再登记。
            var merged = job with { Due = Math.Min(old.Due, job.Due), Until = Math.Min(old.Until, job.Until) };
            status = "Merged";
            if (merged == old) return a;
            var jobs = (Job[])a.Jobs.Clone();
            jobs[i] = merged;
            return Replace(a, jobs);
        }

        // 3. 只有独立新事项才占用该分类名额。满载时无写入，交由来源重试。
        var limit = job.Kind switch { "Bound" => MaxBound, "Review" => MaxReviews, _ => MaxOrdinary };
        if (count >= limit) { status = "Busy"; return a; }
        status = "Accepted";
        return Replace(a, [..a.Jobs, job]);
    }

    /// <summary>先剔除失效项，再选一个当前允许派发的任务。</summary>
    /// <remarks>同刻先处理到期义务，再处理感知，最后回顾。该优先级只作用于角色内部的待办。</remarks>
    /// <param name="a">当前待消费的日程。</param>
    /// <param name="now">与日程使用相同单位的当前逻辑时刻。</param>
    /// <param name="job">所选事项，没有合格任务时为空引用。</param>
    /// <returns>已排除过期项及所选任务的新日程，无变化时为原快照。</returns>
    /// <exception cref="OverflowException">日程实际改变时内容代次已达到长整型上限。</exception>
    public static Agenda Take(Agenda a, long now, out Job? job)
    {
        job = null;
        // 1. 核对排他截止再参加排序，即使已到派发时刻也不能恢复失效项。
        int best = -1, expired = 0;
        for (int i = 0; i < a.Jobs.Length; ++i)
        {
            var current = a.Jobs[i];
            if (current.Until <= now) { expired++; continue; }
            if (current.Due <= now && (best < 0 || Compare(current, a.Jobs[best]) < 0)) best = i;
        }
        // 2. 无改动时复用原数组。否则一次复制剩余项，排除多个过期项仍只增加一次代次。
        if (best == -1 && expired == 0) return a;
        var rest = new Job[a.Jobs.Length - expired - (best >= 0 ? 1 : 0)];
        for (int i = 0, k = 0; i < a.Jobs.Length; ++i)
        {
            var item = a.Jobs[i];
            if (i == best) job = item;
            else if (item.Until > now) rest[k++] = item;
        }
        return Replace(a, rest);
    }

    /// <summary>只按有效期清理日程，不消费可派发项。</summary>
    /// <param name="a">原日程快照。</param>
    /// <param name="now">清理时刻，已到截止的事项立即失效。</param>
    /// <returns>有失效项时返回清理后的新日程，否则保留原快照。</returns>
    /// <exception cref="OverflowException">日程实际改变时内容代次已达到长整型上限。</exception>
    public static Agenda Prune(Agenda a, long now)
    {
        foreach (var j in a.Jobs)
            if (j.Until <= now) return Replace(a, Array.FindAll(a.Jobs, x => x.Until > now));
        return a;
    }

    /// <summary>使指定对象的全部或某一类待办失效。</summary>
    /// <remarks>仅改变未派发事项。已交接的活动仍由其原控制者负责。</remarks>
    /// <param name="a">本次事务可用的日程。</param>
    /// <param name="subject">已经核实受变更影响的对象键。</param>
    /// <param name="kind">可选分类，省略时清理该对象所有分类。</param>
    /// <returns>命中时返回移除相应事项的新快照，未命中则不改代次。</returns>
    /// <exception cref="OverflowException">日程实际改变时内容代次已达到长整型上限。</exception>
    public static Agenda Invalidate(Agenda a, string subject, string? kind = null)
    {
        bool Matches(Job j) => j.Subject == subject && (kind == null || j.Kind == kind);
        if (!Array.Exists(a.Jobs, Matches)) return a;
        return Replace(a, Array.FindAll(a.Jobs, j => !Matches(j)));
    }

    // 同题键必须非空且受长度约束，不做大小写折叠或修剪。
    private static bool Key(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 64;
    // 仅在日程改变后复制并推进代次，溢出时禁止循环复用旧代次。
    private static Agenda Replace(Agenda a, Job[] jobs) => new(jobs, checked(a.Generation + 1));
    // 内部选择先保障核对，再处理普通事件和可选回顾，不能影响其他事务根的顺序。
    private static int Priority(Job job) => job.Kind switch { "Bound" => 0, "Sense" => 1, _ => 2 };

    // 同一类别优先临近截止项，再按到期与固定键排序，消除装配顺序和区域差异。
    private static int Compare(Job x, Job y)
    {
        var c = Priority(x).CompareTo(Priority(y));
        if (c == 0) c = x.Until.CompareTo(y.Until);
        if (c == 0) c = x.Due.CompareTo(y.Due);
        if (c == 0) c = string.CompareOrdinal(x.Topic, y.Topic);
        if (c == 0) c = string.CompareOrdinal(x.Subject, y.Subject);
        return c != 0 ? c : string.CompareOrdinal(x.Instance, y.Instance);
    }
}
