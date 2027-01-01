// ============================================================================
// 模块分层：Domain / Commerce（Avls.Life.Commerce）
// 文件职责：独占技能、职位资格、雇主资金与角色账户，按实际学习或劳动结算。
// ============================================================================

using System.ComponentModel;
using System.Text.Json.Serialization;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Mind;
using Avls.Life.Participation;

namespace Avls.Life.Commerce;

/// <summary>可由宿主扩展的定额工作与培训项目。</summary>
/// <param name="Id">稳定的职位短编号。</param>
/// <param name="Title">可见职业名。</param>
/// <param name="Skill">技能名，相同名称复用同一熟练度。</param>
/// <param name="Minimum">取得工作资格所需等级，零至三。</param>
/// <param name="StudyMinutes">每提升一级的学习分钟数。</param>
/// <param name="WorkMinutes">满足最低要求时的劳动分钟数。</param>
/// <param name="PayFen">完成一份工作结算的实际报酬，单位分，只有账户所有者能够据此记账。</param>
/// <param name="EstimatedPayFen">若只提供收入预估，则用此数公告且标为预估。省略时按已知定额公告。</param>
/// <param name="RequiredTool">工作要求的随身工具类别。练习不要求工具，携带事实由物件提供者核实。</param>
/// <param name="Shift">现场工作的日班表，省略时为原有的远程工作。练习仍可远程进行。</param>
public sealed record Job(string Id, string Title, string Skill, int Minimum, int StudyMinutes, int WorkMinutes, int PayFen,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? EstimatedPayFen = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RequiredTool = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkShift? Shift = null);

/// <summary>技能的已完成学习等级。</summary>
/// <param name="Name">可迁移的技能名。</param>
/// <param name="Level">零至三级。</param>
public sealed record SkillLevel(string Name, int Level);

/// <summary>双方账户已完成的一笔转移。</summary>
/// <param name="Number">按结算先后递增的流水号。</param>
/// <param name="Job">完成的职位项目。</param>
/// <param name="Fen">从雇主转入角色的金额。</param>
/// <param name="At">结算时刻的逻辑刻度。</param>
/// <param name="OperationKey">启用消费后记录工资对应的原工作键，旧档省略。</param>
public sealed record Wage(long Number, string Job, int Fen, long At,
    long? OperationKey = null);

/// <summary>内部账与技能的可信核查快照。</summary>
/// <param name="Balance">角色余额，非负分。</param>
/// <param name="Treasury">单人模式的雇主余额。多人模式固定为零，统一在 EmployerView 核对。</param>
/// <param name="Skills">技能等级快照。</param>
/// <param name="Recent">最近十六笔已记账工资。</param>
/// <param name="Market">装配消费能力时的商户余额与支出流水。旧版不产生此字段。</param>
/// <param name="Roster">现场工作的最近一次考勤与限额账，未装配班次时省略。</param>
/// <param name="Peers">仅选装双边交易时保存私人收付和合作分账。</param>
public sealed record Accounts(long Balance, long Treasury, SkillLevel[] Skills, Wage[] Recent,
    PaymentBook? Market = null,
    ShiftRecord[]? Roster = null,
    PeerBook? Peers = null);

/// <summary>有界远程、到岗职位与学习提供者，不持有身体或世界状态。</summary>
/// <remarks>每次投入只绑定一项工作或学习。岗位定义由受信装配方提供，收益只能在持续会话结算时转移。</remarks>
[Plugin("commerce")]
public sealed partial class CommercePlugin : IAvlsPlugin
{
    private readonly Job[] _jobs;
    private readonly StateRef<Accounts> _accounts;
    private readonly StateRef<long> _revision = StateRef.Define("revision", 0L);
    private readonly ParticipationClock _clock = new("commerce", interruptible: true, resumable: true);

    /// <summary>冻结工作清单和初始资金。</summary>
    /// <param name="jobs">一至两个展示中的职位，每个可提供培训与工作两类机会。</param>
    /// <param name="treasury">初始雇主资金，非负分。</param>
    /// <param name="market">选装的收款方及初始钱包，省略时保持原来仅有工资的账本。</param>
    /// <param name="workplaces">宿主从工作地点表提取的公开名称。不会把完整地图传给账户。</param>
    /// <param name="shared">在同一内核连接公共雇主，不为个人复制预算。</param>
    /// <param name="member">装配现场交易时受信绑定的本方名字。</param>
    /// <exception cref="ArgumentException">职位参数、重复名称或初始资金不合法。</exception>
    public CommercePlugin(Job[] jobs, long treasury, MarketSetup? market = null,
        IReadOnlyDictionary<string, string>? workplaces = null, bool shared = false, string? member = null)
    {
        static bool Valid(string name) => name.Length is > 0 and <= 10 && name.All(char.IsLetterOrDigit);
        if (treasury < 0 || jobs is null or { Length: < 1 or > 2 } ||
            jobs.Any(j => j is null || j.Id is null || j.Title is null || j.Skill is null) ||
            jobs.DistinctBy(j => j.Id).Count() != jobs.Length ||
            jobs.DistinctBy(j => j.Title).Count() != jobs.Length || jobs.Any(j =>
                j.Id.Length is < 1 or > 24 || !j.Id.All(char.IsAsciiLetterOrDigit) || !Valid(j.Title) || !Valid(j.Skill) ||
                j.Minimum is < 0 or > 3 || j.StudyMinutes is < 1 or > 240 || j.WorkMinutes is < 1 or > 240 ||
                j.PayFen is < 1 or > 10000000 || j.EstimatedPayFen is < 1 or > 10000000 ||
                j.RequiredTool is { } tool && (tool.Length > 8 || !Valid(tool) ||
                    string.IsNullOrWhiteSpace(market?.EquipmentSource) || market.CombinedDesk)))
            throw new ArgumentException("职位或账户参数无效。", nameof(jobs));
        _jobs = [.. jobs];
        _initialTreasury = treasury;
        var book = PrepareMarket(market, treasury, out _market);
        if (shared && !SeparatePay) throw new ArgumentException("共享劳动需要独立收款与个人账本。", nameof(market));
        if (shared) _contract = new("employer", _clock);
        if (member is not null && (!shared || string.IsNullOrWhiteSpace(member)))
            throw new ArgumentException("私人交割需要共享世界和真实身份。", nameof(member));
        _member = member;
        _workplaces = FreezeSites(workplaces);
        var roster = _jobs.Where(j => j.Shift is not null).Select(j => new ShiftRecord(j.Id, null, 0, 0, null)).ToArray();
        _accounts = StateRef.Define<Accounts>("accounts", new(market?.OpeningFen ?? 0, shared ? 0 : treasury,
            jobs.Select(j => j.Skill).Distinct().Select(s => new SkillLevel(s, 0)).ToArray(), [], book, roster.Length > 0 ? roster : null,
            member is null ? null : new(0, 0, 0)));
    }

    /// <summary>工作和练习共用同一份由资格过滤的可见清单。</summary>
    /// <value>只开放确定的学习和工作机会。</value>
    public static SensePort Port => new("commerce", "desk", 70, ["practice", "work"], UntilReplaced: true,
        Metric: "balance_fen") { RetainsSlot = true };

    /// <summary>一个远程投入要求清醒、可看屏幕、具备手部和认知容量。</summary>
    /// <value>两类目标使用同一可信业务入口。</value>
    public ActionBinding EngageAction => _clock.Bind("engage", "commerce.engage",
        new("desk", 50, 65, Hands.Either, Awake: true, Screen: true));

    /// <summary>注册会话和守恒检查，只有 Activity 可以开始一项劳动。</summary>
    /// <param name="b">经济插件装配表。</param>
    public void Configure(PluginBuilder b)
    {
        b.RequireMind();
        _clock.Register(b);
        if (_market is not null) RegisterMarket(b);
        RegisterEquipment(b);
        RegisterShifts(b);
        RegisterEmployment(b);
        RegisterPeers(b);
        b.Grant("engage", "lc.activity", Access.Invoke);
        b.Grant("offers", "director", Access.Execute);
        b.Grant("audit", "director", Access.Query);
        b.ValidateTransition(c =>
        {
            var old = c.Before.Get(_accounts);
            var now = c.Current.Get(_accounts);
            long wage = _contract is null ? checked(old.Treasury - now.Treasury) : SharedWage(c, old, now);
            long peer = PeerChange(c, old, now);
            long paid = _market is null ? 0 : CheckPayment(c, old, now, peer);
            if (HasShifts) ValidateRoster(c, old, now, wage);
            if (now.Treasury < 0 || now.Balance < 0 || wage < 0 ||
                checked(now.Balance - old.Balance) != checked(wage - paid + peer) ||
                now.Skills.Any(s => s.Level is < 0 or > 3) ||
                wage > 0 && (now.Recent.Length == 0 || now.Recent[^1].Fen != wage ||
                    now.Recent[^1].Number != checked((old.Recent.LastOrDefault()?.Number ?? 0) + 1) ||
                    !_jobs.Any(j => j.Id == now.Recent[^1].Job && j.PayFen == wage)) ||
                wage == 0 && !now.Recent.SequenceEqual(old.Recent))
                throw new InvalidOperationException("收入、支出、雇主余额与流水不守恒。");
        });
    }

    [Transaction("offers", Modes = Access.Execute, Description = "首次查看可接的工作"), Export]
    private void Offers(PluginTransactionContext ctx)
    {
        if (ctx.States.Get(_revision) != 0) return;
        Publish(ctx);
        if (SeparatePay)
        {
            // 初始余额和以后每笔通知保留相同时长。读取当刻之后的余额须重新查账。
            var opening = ctx.States.Get(_accounts).Balance;
            ctx.Convey(new("receipt", Revision(ctx), FormattableString.Invariant($"我的钱包里有{opening / 100m:0.00}元。"),
                55, 2 * TimeSpan.TicksPerMinute, []));
        }
    }

    [Query("audit", Description = "核对守恒账与技能"), Export]
    private Accounts Audit(PluginQueryContext ctx) => ReadAttendance(ctx, ctx.States.Get(_accounts));

    // 同一技能可跨职位使用。超出门槛的每级熟练度节约一分钟，最短仍需一分钟。
    private sealed record Offer(Job Job, bool Study, string Target, string Phrase, int Minutes);
    private IEnumerable<Offer> Available(Accounts account, string[] tools)
    {
        HashSet<string> training = new(StringComparer.Ordinal);
        foreach (var job in _jobs)
        {
            int level = account.Skills.Single(s => s.Name == job.Skill).Level;
            if (level < 3 && training.Add(job.Skill))
                yield return new(job, true, "s_" + job.Id, "练习" + job.Skill, job.StudyMinutes);
            if (level >= job.Minimum && (_contract is not null || account.Treasury >= job.PayFen) &&
                (job.RequiredTool is null || tools.Contains(job.RequiredTool)))
                yield return new(job, false, "w_" + job.Id, (job.Shift is null ? "做一份" : "到岗做一份") + job.Title,
                    Duration(job, level));
        }
    }

    [Transaction("engage", Description = "按当前资格开始投入"), Export]
    private EffectResult Engage(PluginTransactionContext ctx, [Description("已选择的培训或工作")] string target,
        [Description("原尝试键")] long operationKey)
    {
        var offer = Available(ctx.States.Get(_accounts), Tools(ctx)).SingleOrDefault(o => o.Target == target);
        if (offer is null || !offer.Study && (offer.Job.Shift is not null ||
            !Funded(ctx, ctx.States.Get(_accounts), offer.Job))) return EffectResult.Declined;
        var result = _clock.Begin(ctx, target, operationKey, TimeSpan.FromMinutes(offer.Minutes));
        if (!offer.Study && result.Status == "Started") _contract?.Apply(ctx, operationKey, offer.Job.Id, "work");
        return result;
    }

    [Transaction("interrupt", Description = "仅由活动控制者按原尝试结束未完成的参与"), Export]
    private bool Interrupt(PluginTransactionContext ctx, [Description("原会话号")] string sessionId,
        [Description("已发放的尝试键")] long operationKey)
    {
        var last = OpenAttendance(ctx);
        bool ended = _clock.Interrupt(ctx, sessionId, operationKey);
        if (ended)
        {
            _contract?.Close(ctx, operationKey, false);
            if (last is not null) LoseShift(ctx, last, "Interrupted");
            RefreshOffers(ctx);
        }
        return ended;
    }

    [Transaction("finish", Modes = Access.Predict)]
    private void Finish(PluginTransactionContext ctx)
    {
        var last = OpenAttendance(ctx);
        _clock.Finish(ctx, (target, key, effort) => Complete(ctx, target, key, effort));
        // 超时也要保留付出的时间。正常结薪已在 Complete 中把同一张工单关掉。
        _contract?.Expire(ctx);
        if (last is not null && !_clock.IsOpen(ctx, "w_" + last.Job) && CurrentShift(ctx) is not null)
            LoseShift(ctx, last, "Expired");
        RefreshOffers(ctx);
    }

    private bool Complete(PluginTransactionContext ctx, string target, long key, long effort)
    {
        // 1. 已获得足够的真实投入，再次核对原职位、资格和雇主资金。
        var account = ctx.States.Get(_accounts);
        var offer = Available(account, Tools(ctx)).SingleOrDefault(o => o.Target == target);
        if (offer is null) return false;
        var job = offer.Job;
        long before = Measure(account);
        bool onsite = !offer.Study && job.Shift is not null;
        if (!offer.Study && _contract is not null && _contract.Read(ctx.States) is not { Phase: "Held" }) return false;
        if (onsite && !CloseShift(ctx, account, job, key, effort)) return false;
        if (offer.Study)
        {
            int i = Array.FindIndex(account.Skills, s => s.Name == job.Skill);
            account.Skills[i] = new(job.Skill, account.Skills[i].Level + 1);
        }
        else
        {
            // 2. 双方余额与工资凭据同根更新。短历史回收不能导致流水号复用。
            _contract?.Close(ctx, key, true);
            long serial = checked((account.Recent.LastOrDefault()?.Number ?? 0) + 1);
            account = account with
            {
                Balance = checked(account.Balance + job.PayFen), Treasury = _contract is null ? account.Treasury - job.PayFen : 0,
                Recent = [.. account.Recent.TakeLast(15), new(serial, job.Id, job.PayFen, ctx.Now.Ticks, _market is null ? null : key)]
            };
        }
        ctx.States.Set(_accounts, account);
        if (!offer.Study && _market is not null) WageNotice(ctx, job, account.Balance);
        // 练习可以改变资格，但不声称它就是一次零工资工作。账本写入、凭据和终态必须同根回滚。
        Publish(ctx, offer.Study ? null : new(key, onsite ? "attend" : "work", target, before, effort));
        return true;
    }

    private void Publish(PluginTransactionContext ctx, PersonalChange? change = null)
    {
        var a = ctx.States.Get(_accounts);
        var tools = Tools(ctx);
        if (_market?.EquipmentSource is not null) ctx.States.Set(_shownTools, tools);
        var offers = Available(a, tools).Where(o => o.Study || Funded(ctx, a, o.Job) &&
            (o.Job.Shift is null || CanClockIn(ctx, a, o))).ToArray();
        // 有些职位只能获知大致收入。公告与结构化预估始终用同一来源，不能把结算底数提前交给本人。
        static int Posted(Job job) => job.EstimatedPayFen ?? job.PayFen;
        string terms = string.Join("；", _jobs.Select(j =>
            FormattableString.Invariant($"{j.Title}需{j.Skill}{j.Minimum}级，我有{a.Skills.Single(s => s.Name == j.Skill).Level}级，每份{(j.EstimatedPayFen is null ? "" : "预估")}{Posted(j) / 100m:0.00}元") +
            (j.RequiredTool is { } tool ? $"，需随身带{tool}" : "")));
        string heading = SeparatePay ? "累计工资" : "我的余额为";
        var sentence = FormattableString.Invariant($"{heading}{Measure(a) / 100m:0.00}元。{terms}。");
        // 只能知道当前是否还有任务，不泄露雇主的现金或预估价背后的真实结算金额。
        if (_market is not null && !_jobs.Any(j => Funded(ctx, a, j))) sentence += "现在没有可接的付费任务。";
        if (HasShifts) sentence = RosterText(ctx, a);
        // 只根据本人能看到的技能和资格要求表达准备关系。未来岗位是否仍可接取要到时再看。
        Possibility Describe(Offer offer)
        {
            if (!offer.Study) return new(offer.Job.Shift is null ? "work" : "attend", offer.Target, offer.Phrase, Repeatable: true,
                Estimate: new(Posted(offer.Job), offer.Minutes * TimeSpan.TicksPerMinute));
            int level = a.Skills.Single(s => s.Name == offer.Job.Skill).Level;
            var prepares = _jobs.FirstOrDefault(j => j.Skill == offer.Job.Skill && level < j.Minimum);
            return new("practice", offer.Target, offer.Phrase,
                prepares is null ? null : prepares.Shift is null ? "work" : "attend", Repeatable: true,
                Estimate: new(null, offer.Minutes * TimeSpan.TicksPerMinute));
        }
        var options = offers.Select(Describe).ToArray();
        if ((HasShifts || _contract is not null) && !Changed(ctx, sentence, options) && change is null) return;
        long v = checked(ctx.States.Get(_revision) + 1);
        ctx.States.Set(_revision, v);
        ctx.Convey(new("desk", v, sentence, 55, Perception.UntilChanged, options,
            Measure: new(Desk.Metric!, Measure(a), change)));
    }
}
