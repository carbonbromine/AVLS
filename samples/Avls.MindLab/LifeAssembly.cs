// ============================================================================
// 模块分层：Sample - MindLab（Avls.MindLab）
// 文件职责：将已定义的感知线路、翻译关系和业务能力装配到单个角色或共享世界中的个人插件组。
// ============================================================================

using Avls.Framework;
using Avls.MindLab.Archive;
using Avls.Life.Activity;
using Avls.Life.Body;
using Avls.Life.Commerce;
using Avls.Life.Dm;
using Avls.Life.Memory;
using Avls.Life.Messenger;
using Avls.Life.Mind;
using Avls.Life.Projects;
using Avls.Life.Transit;
using Avls.Life.World;
using Avls.Life.Society;

namespace Avls.MindLab;

/// <summary>单角色验证环境。只设置初始条件和职业定义，不预排角色决定。</summary>
/// <remarks>持有管理客户端的代码限于装配、外部事件注入与验收。扮演服务只接受 Mind 的中文文字。</remarks>
public static partial class LifeAssembly
{
    /// <summary>当前角色只有气质、需要和感知节律。计划与个人看法只能由本人提交。</summary>
    /// <param name="projects">将真实安装的项目加入可注意的主题。</param>
    /// <returns>不携带任何旧的规划、反思或价值运算配置。</returns>
    public static MindProfile Person(ProjectSpec[]? projects = null)
    {
        var initial = Temperament;
        var ports = new ProjectPlugin(projects ?? DefaultProjects).Ports;
        return new MindProfile(initial.Needs, [.. initial.Links,
            .. ports.Select(p => new NeedLink("growth", p.Source, p.Topic, 95, "advance", 36))], initial.Breadth)
            { During = new() };
    }

    /// <summary>按实际装配的主题关联身体感受。关联只改变注意，选择和预期仍来自本人。</summary>
    /// <param name="environment">与世界提供者相同的起始条件。</param>
    /// <param name="projects">可选的个人项目。</param>
    /// <param name="jobs">装有班次时，将本人对收入的需要也关联到实际到岗做法。</param>
    /// <returns>保留上一版的主体和在办感知协议。没有任何物品名称或目标匹配规则。</returns>
    public static MindProfile Resident(LivingEnvironment environment, ProjectSpec[]? projects = null, Job[]? jobs = null)
    {
        environment.Validate();
        var initial = Person(projects);
        var ports = new WorldPlugin(environment.World).Ports;
        return initial with
        {
            Links = [.. initial.Links.Where(l => l.Source != "world"),
                new("comfort", "body", "feeling", 90, "sleep"),
                new("curiosity", "world", "surroundings", 60, "survey"),
                .. jobs?.Any(j => j?.Shift is not null) == true ?
                    [new NeedLink("security", "commerce", "desk", 100, "attend", 38)] : Array.Empty<NeedLink>(),
                .. environment.Economy?.WalletSeconds is null ? Array.Empty<NeedLink>() :
                    [new NeedLink("security", "wallet", "account", 70, "statement")],
                .. ports.Where(p => p.Keys.Contains("consume")).Select(p =>
                    new NeedLink("comfort", p.Source, p.Topic, 90, "consume")),
                .. ports.Where(p => p.Keys.Contains("serve")).Select(p =>
                    new NeedLink("comfort", p.Source, p.Topic, 90, "serve"))]
        };
    }

    /// <summary>历史算法仅在样例显式提供旧档配置时装配。正式 Mind 程序集与其无引用关系。</summary>
    /// <param name="ports">可感知的投影。</param>
    /// <param name="vigilance">清醒门控。</param>
    /// <param name="identity">初始人设。</param>
    /// <param name="prompts">提示模板。</param>
    /// <param name="rhythm">感知节律。</param>
    /// <param name="profile">新配置或需要复现的旧实验配置。</param>
    /// <returns>与该协议对应的唯一感知插件。</returns>
    public static IAvlsPlugin CreateMind(SensePort[] ports, string vigilance, string identity,
        MindPrompts? prompts = null, MindRhythm? rhythm = null, MindProfile? profile = null) =>
        profile is RecordedProfile old
            ? new RecordedMindPlugin(ports, vigilance, identity, prompts, rhythm, old)
            : new MindPlugin(ports, vigilance, identity, prompts, rhythm, profile);

    /// <summary>第七阶段的定性规划，保留历史记录中的固定缓解策略。</summary>
    /// <value>每次产生一份独立的配置。</value>
    public static RecordedProfile PlanningOnly => Disposition with { Planning = new() };

    /// <summary>把本人的储蓄愿望绑定到可获知的余额。职业、工资、投入次数均可变化。</summary>
    /// <value>第八阶段的收益配置。目标使用分作为最小单位，显示时转换到元。</value>
    public static RecordedProfile Intentional
    {
        get
        {
            var profile = PlanningOnly;
            return profile with
            {
                Links = profile.Links.Select(l => l.Need == "security" ? l with { Relief = 0 } : l).ToArray(),
                Criteria = [new("security", "commerce", "desk", "balance_fen", "可用余额", "元", 0, 2400, Decimals: 2)]
            };
        }
    }

    /// <summary>在已掌握的目标和预期效果之上，允许本人在行动过程中随情况变化重新权衡。</summary>
    /// <value>第五版自主生活的默认配置。</value>
    public static RecordedProfile Adaptive => Intentional with { Engagement = new() };

    /// <summary>在行动中权衡是否让位，并独立记起、重新选择和接续原投入。</summary>
    /// <value>第六版自主生活的默认配置。</value>
    public static RecordedProfile Resumable => Intentional with { Engagement = new() { Resumption = new() } };

    /// <summary>第七版示范中的两项独立个人项目。出现只投递感知，不指定角色是否去做。</summary>
    /// <value>宿主可换成其他内容、持续时间与开放时刻。</value>
    public static ProjectSpec[] DefaultProjects =>
        [new("journal", "整理旅行手记", 16, 35), new("sketch", "给速写上色", 7, 160)];

    /// <summary>生活环境同时有带薪工作和个人事务时，默认说明个人项目的实际条件。</summary>
    /// <value>只补充本人可知信息，不改动机会数量、出现时间、显著度或耗时。</value>
    public static ProjectSpec[] PersonalProjects =>
        DefaultProjects.Select(item => item with { DiscloseTerms = true }).ToArray();

    /// <summary>在单项机制上启用多项回忆、遗忘与优先级竞争。</summary>
    /// <value>默认把个人项目与成长需要关联。自定义配置可改变这些关联。</value>
    public static RecordedProfile Managing => ForProjects(DefaultProjects);

    /// <summary>在多项事务的真实后果上观察自我倾向，按经历校准下一次估计和计划。</summary>
    /// <value>每次构造独立配置。未注入任何初始成功、失败或自我评价样本。</value>
    public static RecordedProfile Reflective => Managing with { Reflection = new() };

    /// <summary>第九版自主协议。在反思之上逐步认识自己的身份、价值取舍与方法倾向。</summary>
    /// <value>使用已有愿望作为可分辨的方向，不预先写入人格经历或偏好结论。</value>
    public static RecordedProfile Evolving => Reflective with { Identity = new() };

    /// <summary>第十版自主协议。角色逐步形成并整合自己的处事原则。</summary>
    /// <value>没有预置原则和名称，只有共同的学习与权衡条件。</value>
    public static RecordedProfile Integrating => Evolving with { Formation = new() };

    /// <summary>按装配方提供的主题建立示范关联。内容、出现顺序和时长都不参与绑定。</summary>
    /// <param name="projects">当前真实安装的独立项目。</param>
    /// <returns>一份采用默认未完事务策略的独立配置。</returns>
    public static RecordedProfile ForProjects(ProjectSpec[] projects)
    {
        var profile = Resumable;
        var ports = new ProjectPlugin(projects).Ports;
        return profile with
        {
            Links = [.. profile.Links, .. ports.Select(p => new NeedLink("growth", p.Source, p.Topic, 95, "advance", 36))],
            Engagement = new() { Resumption = new() { Portfolio = new() } }
        };
    }

    /// <summary>示范用的初始职业，可由宿主替换。</summary>
    /// <value>职位需要一级技能，每次完整工作转账十二元。</value>
    public static Job[] DefaultJobs => [new("copy", "文字校对", "校对", 1, 3, 5, 1200)];

    /// <summary>示范装配的个人倾向。关联只影响关注和得到结果时的体验，不规定行动次序。</summary>
    /// <value>每次取用独立的配置，调用方可替换需要和关联。</value>
    public static RecordedProfile Disposition
    {
        get
        {
            var initial = Temperament;
            return new(initial.Needs, initial.Links, initial.Breadth, initial.Persistence, initial.Reactivity);
        }
    }

    private static MindProfile Temperament => new(
        [
            new("comfort", "让身体舒服些", 100),
            new("security", "让以后的日子更有保障", 92, 68, TimeSpan.FromHours(8)),
            new("connection", "和在意的人保持联系", 88, 62, TimeSpan.FromHours(4)),
            new("growth", "让自己有点长进", 78, 60, TimeSpan.FromHours(6)),
            new("curiosity", "接触一点新鲜事", 65, 45, TimeSpan.FromHours(3))
        ],
        [
            new("comfort", "body", "feeling", 100),
            new("comfort", "body", "feeling", 90, "rest"),
            new("comfort", "world", "surroundings", 95, "drink"),
            new("security", "commerce", "desk", 70),
            new("security", "commerce", "desk", 100, "work", 38),
            new("growth", "commerce", "desk", 90, "practice", 48),
            new("connection", "im", "alert", 85, "read", 10),
            new("connection", "im", "letter", 100, "reply", 45),
            new("curiosity", "transit", "routes", 70, "ride", 32)
        ], Breadth: 3);

    /// <summary>建立独立实例，使用手动逻辑时钟。</summary>
    /// <param name="dryMinutes">初始距饮水时长。</param>
    /// <param name="awakeMinutes">初始清醒时长。</param>
    /// <param name="water">起点可用的饮水份数。</param>
    /// <param name="reverse">反向安装插件，用于复核装配顺序独立性。</param>
    /// <param name="jobs">可选的扩展职位清单。</param>
    /// <param name="treasury">未指定环境资金时的雇主预算，单位分。</param>
    /// <param name="semantic">使用独立语义解释，启用时忽略本地兼容别名。</param>
    /// <param name="prompts">传给这一实例的角色模板，省略时用 Mind 的默认定义。</param>
    /// <param name="profile">装配方提供的需要与气质。省略时保持基础策略。新版自主运行会传入示范倾向或指定配置。</param>
    /// <param name="projects">可替换的个人项目清单。启用多项认知时省略会安装默认项目。</param>
    /// <param name="persona">一段初始人设。不给出任何行动权限或预先写好的经历。</param>
    /// <param name="legacyBodySeparator">仅在复现旧语义协议时将数字内的冒号也视为原话分隔。</param>
    /// <param name="combinedDesk">仅在复现第十三版实验时使用当时的联合公告。</param>
    /// <param name="environment">传入时启用连续生理和生活空间，替代旧的饮水时间、清醒时间及存量。</param>
    /// <returns>尚未启动的应用，由受信调用者管理生命周期。</returns>
    public static AvlsApplication Build(int dryMinutes = 55, int awakeMinutes = 30, int water = 2, bool reverse = false,
        Job[]? jobs = null, long treasury = 10000, bool semantic = false, MindPrompts? prompts = null,
        MindProfile? profile = null, ProjectSpec[]? projects = null, string? persona = null,
        LivingEnvironment? environment = null, bool combinedDesk = false, bool legacyBodySeparator = false)
    {
        var plugins = Components(dryMinutes, awakeMinutes, water, jobs, treasury, semantic, prompts, profile, projects,
            persona, environment, combinedDesk, false, legacyBodySeparator);
        var builder = AvlsApplication.CreateBuilder().UseManualClock().StartAt(TimeSpan.FromHours(environment?.StartHour ?? 9))
            .AddPrincipal("director").AddPrincipal("inbox")
            .AddModelPrincipal("actor", "lc.mind.observe", "lc.dm.intend");
        foreach (var plugin in reverse ? plugins.Reverse() : plugins) builder.AddPlugin(plugin);
        return builder.Build();
    }

    // 同一套角色、DM、Activity 及业务插件。共享模式只改变公共资源的所有者和作用域。
    private static IAvlsPlugin[] Components(int dryMinutes, int awakeMinutes, int water, Job[]? jobs, long treasury,
        bool semantic, MindPrompts? prompts, MindProfile? profile, ProjectSpec[]? projects, string? persona,
        LivingEnvironment? environment, bool combinedDesk, bool shared, bool legacyBodySeparator,
        SocialPlugin? social = null, string? member = null, OpeningLot[]? opening = null)
    {
        environment?.Validate();
        if (environment is not null)
        {
            if (profile is RecordedProfile) throw new ArgumentException("历史策略不能混用新世界。", nameof(profile));
            if (profile is null)
            {
                profile = Resident(environment, projects, jobs);
                if (social is not null)
                    profile = profile with
                    {
                        Links = [.. profile.Links, .. social.Ports.Select(p =>
                            new NeedLink("connection", p.Source, p.Topic, 70, "speak", 12))]
                    };
            }
        }
        var tools = (jobs ?? DefaultJobs).Select(j => j?.RequiredTool).OfType<string>().Distinct().ToArray();
        if ((tools.Length > 0 || environment?.World.Goods.Any(g => g.Tool is not null) == true) &&
            (environment?.Economy is null || combinedDesk))
            throw new ArgumentException("工具资格需要第十四版生活环境。", nameof(jobs));
        var sites = (jobs ?? DefaultJobs).Select(j => j?.Shift?.Site).OfType<string>().Distinct().ToArray();
        bool timed = sites.Length > 0 || environment?.Links.Any(l => l.Service is not null) == true;
        if (timed && (environment?.Economy is null || combinedDesk))
            throw new ArgumentException("班次和车次需要新版生活环境。", nameof(environment));
        var names = environment?.World.Places.Where(p => sites.Contains(p.Id))
            .ToDictionary(p => p.Id, p => p.Name, StringComparer.Ordinal);
        var world = environment is null
            ? new WorldPlugin([new("home", "住处", water), new("studio", "共享工作室", 1)], "home")
            : new WorldPlugin(environment.World, tools, sites, shared, member, opening);
        var body = environment is null ? new BodyPlugin("home", dryMinutes, awakeMinutes) :
            new BodyPlugin(environment.World.Start, environment.Body, social is not null, world.InitialGrams);
        var transit = new TransitPlugin(environment?.Links ??
            [new("home", "studio", "坐班车去共享工作室", 8), new("studio", "home", "坐班车回住处", 7)], logRides: timed || shared);
        var station = transit.HasSchedule ? new StationPlugin() : null;
        var im = new MessengerPlugin();
        // 宿主只装配需收费的能力。账户看不到地图和身体，交通与世界都无权读取钱包。
        var seed = environment?.Economy;
        var wallet = seed?.WalletSeconds is { } seconds ? new WalletPlugin(seconds) : null;
        PriceBook[] books = [new("world", world.Prices), new("transit", transit.Prices)];
        var commerce = new CommercePlugin(jobs ?? DefaultJobs, seed?.EmployerFen ?? treasury,
            seed is null ? null : new(seed.OpeningFen, books.Where(b => b.Prices.Length > 0).ToArray(), wallet is not null,
                tools.Length > 0 ? "world" : null, combinedDesk), names, shared, member);
        if (profile is RecordedProfile { Engagement.Resumption.Portfolio: not null } || profile?.During is not null)
            projects ??= seed is not null && !combinedDesk ? PersonalProjects : DefaultProjects;
        var personal = projects is null ? null : new ProjectPlugin(projects);
        var ports = personal?.Ports ?? [];

        // 感知、受信翻译表、实际执行声明分别装配。没有一张表能单独让模型调用业务能力。
        // 新版用本人实际配置的条件表达具体目标，避免固定人设与别的金额、量纲冲突。旧档保留当时的原文。
        string identity = profile is RecordedProfile { Criteria: not null } || profile?.During is not null
            ? "我叫小岚，靠零工生活。我想靠自己的本事有些积蓄，也在意朋友的来信和自己的身体。"
            : "我叫小岚，靠零工生活。我想靠自己的本事攒够二十四元，也在意朋友的来信和自己的身体。";
        if (timed || shared) prompts ??= MindPrompts.WithRestatementRepair;
        var worldPorts = world.Ports;
        var socialPorts = social?.Ports ?? [];
        var mind = CreateMind([body.Feeling, .. worldPorts, transit.Routes, commerce.Desk,
            .. seed is null ? Array.Empty<SensePort>() : [CommercePlugin.ReceiptPort],
            .. wallet is null ? Array.Empty<SensePort>() : [WalletPlugin.Port], .. MessengerPlugin.Ports, .. ports, .. socialPorts],
            "body", persona ?? identity, prompts, timed || shared ? MindRhythm.Default with { ShowClock = true } : null, profile);
        Route[] physical = environment is null
            ? [new("body", "feeling", "rest", "rest", ["歇一会儿"]),
               new("world", "surroundings", "drink", "drink", ["喝水", "喝点水", "喝口水"])]
            : [.. worldPorts.Prepend(body.Feeling).SelectMany(p =>
                p.Keys.Select(key => new Route(p.Source, p.Topic, key, key, [])))];
        var dm = new DmPlugin([
            .. physical,
            .. socialPorts.SelectMany(p => p.Keys.Select(key =>
                new Route(p.Source, p.Topic, key, key, [], QuotedText: key == "speak", DirectQuote: key == "speak",
                    OptionalQuote: key == "respond"))),
            .. wallet is null ? Array.Empty<Route>() : [new Route("wallet", "account", "statement", "statement", [])],
            new("transit", "routes", "ride", "ride", []),
            .. station is null ? Array.Empty<Route>() : [new Route("transit", "routes", "waitride", "waitride", [])],
            .. sites.Length == 0 ? Array.Empty<Route>() : [new Route("commerce", "desk", "attend", "attend", [])],
            new("commerce", "desk", "work", "engage", []),
            new("commerce", "desk", "practice", "engage", []),
            .. ports.Select(p => new Route(p.Source, p.Topic, "advance", "project", [])),
            new("im", "alert", "read", "read", ["看看手机消息", "查看未读消息", "查看手机上的未读消息", "看一下手机消息"]),
            new("im", "letter", "reply", "reply", ["回复", "回复消息"], QuotedText: true)
        ], semantic) { LegacyBodySeparator = legacyBodySeparator };
        var activity = new ActivityPlugin(["lc.dm"], "lc.dm", "body",
            [.. world.Actions, .. body.Actions, transit.RideAction, commerce.EngageAction, .. im.Actions, .. social?.Actions ?? [],
                .. station is null ? Array.Empty<ActionBinding>() : [station.WaitAction],
                .. sites.Length == 0 ? Array.Empty<ActionBinding>() : [commerce.AttendAction],
                .. wallet is null ? Array.Empty<ActionBinding>() : [wallet.Action],
                .. personal is null ? Array.Empty<ActionBinding>() : [personal.Action]]);
        IAvlsPlugin[] plugins = [mind, new MemoryPlugin(), dm, activity, body, world, transit, commerce, im,
            .. social is null ? Array.Empty<IAvlsPlugin>() : [social],
            .. station is null ? Array.Empty<IAvlsPlugin>() : [station],
            .. wallet is null ? Array.Empty<IAvlsPlugin>() : [wallet],
            .. personal is null ? Array.Empty<IAvlsPlugin>() : [personal]];
        return plugins;
    }

    /// <summary>在正式启动后由各所有者投递初始主观信息，不产生模型决定。</summary>
    /// <param name="app">本装配建立且已启动的应用。</param>
    /// <returns>所有初始感知已各自提交。</returns>
    /// <exception cref="InvalidOperationException">初始化根未提交。</exception>
    public static Task OrientAsync(AvlsApplication app) => OrientAsync(app.Client("director"));

    private static async Task OrientAsync(CapabilityClient client)
    {
        List<string> entries = ["body.feel", "world.look", "transit.orient", "commerce.offers"];
        foreach (string optional in new[] { "projects.orient", "wallet.orient" })
            if (client.Discover(Access.Execute).Any(c => c.Name == optional)) entries.Add(optional);
        foreach (string entry in entries)
        {
            var result = await client.ExecuteAsync(new(entry));
            if (result.Status != CallStatus.Committed) throw new InvalidOperationException($"初始化失败 {entry} {result.Status}");
        }
    }
}
