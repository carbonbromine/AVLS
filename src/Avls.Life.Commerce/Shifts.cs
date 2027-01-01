// ============================================================================
// 模块分层：Domain / Commerce（Avls.Life.Commerce）
// 文件职责：按真实班次、地点、有效工时和每班份额决定何时可以到岗。只签发机会，不替本人安排通勤。
// ============================================================================

using System.ComponentModel;
using System.Text.Json.Serialization;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Mind;
using Avls.Life.Participation;

namespace Avls.Life.Commerce;

/// <summary>每天重复的一个到岗工作窗口。跨午夜时名额仍归开班当天。</summary>
/// <param name="Site">工作场地编号，仅用于装配与在场核验。</param>
/// <param name="Opens">从当地零点起的分钟数，含该刻。</param>
/// <param name="Closes">从当地零点起的分钟数，恰好在此刻完工可结清，不能新开工。</param>
/// <param name="Limit">每个班次可以完成的份数。未发薪的尝试不占用份额。</param>
/// <param name="PostLastStart">是否在公告里明示按本人当前技能、不间断工作计算的最晚开工时刻。</param>
public sealed record WorkShift(string Site, int Opens, int Closes, int Limit = 1,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool PostLastStart = false)
{
    internal const long Minute = TimeSpan.TicksPerMinute, Day = TimeSpan.TicksPerDay;
    internal long Length => (Closes - Opens + 1440) % 1440 * Minute;

    // 仅在跨午夜的首日清晨，开班可能早于模拟零点。不能把负刻度截成零，否则会更改夜班期限。
    internal long Window(long now) => now - (now % Day - Opens * Minute + Day) % Day;
}

/// <summary>现场工作机会与远程练习共用业务位置，分别核对两种操作的资源和实际目标。</summary>
public sealed partial class CommercePlugin
{
    private readonly Dictionary<string, string> _workplaces;
    private bool HasShifts => _workplaces.Count > 0;
    private sealed record Posting(string Text, Possibility[] Options);
    private readonly StateRef<Posting> _postedJobs = StateRef.Define<Posting>("posted_jobs", new("", []));

    /// <summary>到岗劳动需要同时获得双手和注意力，不能降格为手机上的远程操作。</summary>
    /// <value>装配现场班次时由 Activity 注册。开工和发薪各自重验在场。</value>
    public ActionBinding AttendAction => _clock.Bind("attend", "commerce.attend",
        new("onsite", 55, 70, Hands.Both, Awake: true));

    private Dictionary<string, string> FreezeSites(IReadOnlyDictionary<string, string>? sites)
    {
        Dictionary<string, string> registered = new(StringComparer.Ordinal);
        foreach (var j in _jobs)
        {
            if (j.Shift is not { } shift) continue;
            if (!SeparatePay || shift.Site is not { Length: > 0 and <= 32 } || !shift.Site.All(char.IsAsciiLetterOrDigit) ||
                sites is null || !sites.TryGetValue(shift.Site, out string? label) ||
                string.IsNullOrWhiteSpace(label) || label.Length > 24 || label.Any(char.IsControl) ||
                shift.Opens is < 0 or >= 1440 || shift.Closes is < 0 or >= 1440 ||
                shift.Length < j.WorkMinutes * WorkShift.Minute || shift.Limit is < 1 or > 100)
                throw new ArgumentException("现场职位缺少合法工作地点、时间、名额或经济环境。", "jobs");
            registered[shift.Site] = label;
        }
        if (registered.Count > 0)
        {
            // 验证所有可能公告的上界。不能运行到涨工资或技能提升时才因超长导致结算回滚。
            string longest = PayHeading(_initialTreasury) + string.Join("；", _jobs.Select(j =>
                Terms(j, 0, j.Shift is null ? "" : registered[j.Shift.Site], "已过最晚开工时刻"))) + "。";
            // 提升技能后最晚开工时刻可能从深夜跨到次日凌晨。
            int dates = _jobs.Count(j => j.Shift is { PostLastStart: true } s &&
                s.Closes < s.Opens && s.Closes < j.WorkMinutes) * 2;
            if (longest.Length + dates > 160)
                throw new ArgumentException("班表公告可能超过一条感知的字数上限，请缩短岗位或场地名称。", "jobs");
        }
        return registered;
    }

    private void RegisterShifts(PluginBuilder b)
    {
        if (!HasShifts) return;
        b.RequireState<string>("world.presence");
        b.Grant("presence", "world", Access.Invoke);
        b.Grant("attend", "lc.activity", Access.Invoke);
        b.Predict(ShiftBoundary);
    }

    private static int Duration(Job j, int level) => Math.Max(1, j.WorkMinutes - Math.Max(0, level - j.Minimum));
    private static int Level(Accounts a, Job job) => a.Skills.Single(s => s.Name == job.Skill).Level;
    private static ShiftRecord Sheet(Accounts a, Job job) => a.Roster!.Single(s => s.Job == job.Id);
    private static int Left(Accounts a, Job job, long window)
    {
        var sheet = Sheet(a, job);
        return job.Shift!.Limit - (sheet.Window == window ? sheet.Units : 0);
    }

    private bool CanClockIn(PluginReadContext ctx, Accounts account, Offer offer)
    {
        var s = offer.Job.Shift!;
        long now = ctx.Now.Ticks, start = s.Window(now);
        return ctx.States.Get<string>("world.presence") == s.Site && LeftHere(ctx, account, offer.Job, start) > 0 && Funded(ctx, account, offer.Job) &&
            now - start <= s.Length - offer.Minutes * WorkShift.Minute;
    }

    [Transaction("attend", Description = "在工作场地开始原班次的一份劳动"), Export]
    private EffectResult Attend(PluginTransactionContext ctx, [Description("本人实际选择的现场职位")] string target,
        [Description("原工作尝试键")] long operationKey)
    {
        var a = ctx.States.Get(_accounts);
        var offer = Available(a, Tools(ctx)).SingleOrDefault(o => o.Target == target);
        if (offer is not { Study: false, Job.Shift: { } shift } || !CanClockIn(ctx, a, offer))
            return EffectResult.Declined;
        long now = ctx.Now.Ticks, start = shift.Window(now);
        long duration = offer.Minutes * WorkShift.Minute;
        if (start > long.MaxValue - shift.Length) return EffectResult.Declined;
        long close = start + shift.Length;
        var result = _clock.Begin(ctx, target, operationKey, TimeSpan.FromTicks(duration), TimeSpan.FromTicks(close));
        if (result.Status != "Started") return result;
        _contract?.Apply(ctx, operationKey, offer.Job.Id, "attend");
        var entry = new Attendance(offer.Job.Id, shift.Site, operationKey, start, close, now,
            Math.Min(close, now + 4 * duration), duration, 0, null, "OnDuty");
        WriteEntry(a, entry);
        ctx.States.Set(_accounts, a);
        return result;
    }

    // 开班、下班和最晚开工后的首个刻度才可能改变公告。提前到场、培训完成与离场由事件即时重算。
    private IEnumerable<Prediction> ShiftBoundary(PluginReadContext ctx, TimeSpan horizon)
    {
        if (ctx.States.Get(_revision) == 0) yield break;
        var a = ctx.States.Get(_accounts);
        long now = ctx.Now.Ticks, next = long.MaxValue;
        foreach (var j in _jobs)
        {
            if (j.Shift is not { } s || !Funded(ctx, a, j)) continue;
            long elapsed = now - s.Window(now);
            long last = s.Length - Duration(j, Level(a, j)) * WorkShift.Minute;
            next = Math.Min(next, elapsed <= last ? last - elapsed + 1 :
                elapsed < s.Length ? s.Length - elapsed : WorkShift.Day - elapsed);
        }
        if (next != long.MaxValue && next <= horizon.Ticks - now) yield return new(TimeSpan.FromTicks(now + next), "shift");
    }

    [Transaction("shift", Modes = Access.Predict)]
    private void Shift(PluginTransactionContext ctx) => RefreshShiftBoard(ctx);

    [Transaction("presence", Description = "工作场地的在场事实已经改变"), Export]
    private void Presence(PluginTransactionContext ctx) => RefreshShiftBoard(ctx);

    private void RefreshShiftBoard(PluginTransactionContext ctx)
    {
        if (ctx.States.Get(_revision) == 0) return;
        var tools = Tools(ctx);
        var a = ctx.States.Get(_accounts);
        // 这一业务位置仍被原目标占用。其他岗位、班次、工具发生变化时，不撤回仍有效的在办进度。
        if (OpenAttendance(ctx) is { } active)
        {
            var job = _jobs.Single(j => j.Id == active.Job);
            bool here = ctx.States.Get<string>("world.presence") == active.Site;
            if (here && (job.RequiredTool is null || tools.Contains(job.RequiredTool))) return;
            LoseShift(ctx, active, here ? "MissingTool" : "Left");
        }
        else if (Available(a, tools).Any(o => (o.Study || o.Job.Shift is null) && _clock.IsOpen(ctx, o.Target))) return;
        Publish(ctx);
    }

    private bool Changed(PluginTransactionContext ctx, string sentence, Possibility[] options)
    {
        var previous = ctx.States.Get(_postedJobs);
        if (previous.Text == sentence && previous.Options.SequenceEqual(options)) return false;
        ctx.States.Set(_postedJobs, new(sentence, options));
        return true;
    }

    private static string PayHeading(long total) =>
        FormattableString.Invariant($"累计工资{total / 100m:0.00}元。到岗单最迟收班时做完，离场不保留。");

    private static string Terms(Job j, int level, string place, string status)
    {
        static string At(int minute) => FormattableString.Invariant($"{minute / 60:00}:{minute % 60:00}");
        string location = j.Shift is { } s
            ? $"{place}每天{At(s.Opens)}至{(s.Closes < s.Opens ? "次日" : "")}{At(s.Closes)}" : "远程";
        if (j.Shift is { PostLastStart: true } shift)
        {
            int last = (shift.Closes - Duration(j, level) + 1440) % 1440;
            location += $"，最迟{(last < shift.Opens ? "次日" : "")}{At(last)}开工";
        }
        string tool = j.RequiredTool is { } t ? $"需带{t}，" : "";
        string price = FormattableString.Invariant($"{(j.EstimatedPayFen is null ? "" : "约")}{(j.EstimatedPayFen ?? j.PayFen) / 100m:0.00}元");
        string skill = j.Minimum == 0 ? $"{j.Skill}不限等级" : $"需{j.Skill}{j.Minimum}级";
        return FormattableString.Invariant($"{j.Title}（{location}）{skill}，我{level}级，{tool}每单{Duration(j, level)}分钟挣{price}，{status}");
    }

    private string RosterText(PluginReadContext ctx, Accounts a)
    {
        long now = ctx.Now.Ticks;
        string Status(Job j)
        {
            if (_contract is not null && j.Shift is { } shift && Notice(ctx, j) is { Held: > 0 } board &&
                board.Window == shift.Window(now) && board.Occupied == shift.Limit) return "名额已被接下";
            if (!Funded(ctx, a, j)) return "暂无单";
            if (j.Shift is not { } s) return "有单";
            long window = s.Window(now);
            if (now - window >= s.Length) return "未开班";
            int left = LeftHere(ctx, a, j, window);
            if (left == 0) return "本班已满";
            if (now - window > s.Length - Duration(j, Level(a, j)) * WorkShift.Minute)
                return "已过最晚开工时刻";
            string here = ctx.States.Get<string>("world.presence") == s.Site ? "在场" : "未到场";
            return FormattableString.Invariant($"{here}余{left}单");
        }
        return PayHeading(Measure(a)) + string.Join("；", _jobs.Select(j =>
            Terms(j, Level(a, j), j.Shift is { } s ? _workplaces[s.Site] : "", Status(j)))) + "。";
    }
}
