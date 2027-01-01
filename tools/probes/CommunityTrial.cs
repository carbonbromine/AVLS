// ============================================================================
// 模块分层：Tool / Mind（共同世界长时验收）
// 文件职责：以受限观察做长时随机输入，对照正反装配、重连和同根核账。
// ============================================================================

using System.Security.Cryptography;
using System.Text.Json;
using Avls.Framework;
using Avls.Life.Body;
using Avls.Life.Commerce;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.Life.Mind;
using Avls.Life.Society;
using Avls.Life.Transit;
using Avls.Life.World;
using Avls.MindLab;

// 用相同配置生成八名不同身份的居民，身体和钱包仍来自各自起点。只使用离线精确选项通道。
var seed = JsonSerializer.Deserialize<Community>(File.ReadAllText(args[0]))!;
var residents = Enumerable.Range(0, 8).Select(i => seed.People[i % seed.People.Length] with
{
    Id = $"r{i}", Persona = $"我的代号是{i}，我在这里生活。"
}).ToArray();
var town = seed with
{
    People = residents,
    Society = seed.Society is { } rules ? rules with
    {
        Faces = residents.Select((p, i) => new Face(p.Id, $"穿{i}号衣的人", $"居民{i}")).ToArray()
    } : null
};
int minutes = int.Parse(args[1]);
var normal = await Run(false);
var alternate = await Run(true);
if (!normal.SequenceEqual(alternate)) throw new InvalidOperationException("两次事件或账本不同。");
Console.WriteLine($"Matched {minutes} minutes, SHA256 {Convert.ToHexString(SHA256.HashData(normal))}");

static T Read<T>(CapabilityClient client, string watch) => client.Query(new(watch)).Result.ReadAs<T>();

async Task<byte[]> Run(bool reverse)
{
    await using var app = LifeAssembly.BuildCommunity(town, semantic: false, reverse: reverse);
    await app.StartAsync();
    await LifeAssembly.OrientCommunityAsync(app);
    var people = app.ModelScopes.ToArray();
    // 只重建会话，不重置个人的取样序列或服务时钟。
    var draws = people.Select((_, i) => new Sampler(i, town.Society is not null)).ToArray();
    var target = app.Now + TimeSpan.FromMinutes(minutes);
    var observer = app.Client("observer");
    List<ResidentEvent> events = [];
    int turns = 0, batches = 0, steps = 0;
    for (int round = 1; ; round++)
    {
        if (batches >= 1024 || round > 1024) throw new InvalidOperationException("没有在上限前到达目标。");
        var sessions = people.Select((p, i) => new MindSession(app, draws[i], draws[i],
            keepHistory: false, scope: p, serviceClock: draws[i])).ToArray();
        CommunityRun run;
        try
        {
            run = await MindSession.RunTogetherAsync(reverse ? sessions.Reverse() : sessions, target,
                maxBatches: reverse ? 9 : 40, maxSteps: 4096);
        }
        finally
        {
            foreach (var s in sessions) await s.DisposeAsync();
        }
        events.AddRange(run.Events);
        turns += run.Turns;
        steps += run.Steps;
        batches += run.Batches;
        var employer = Read<EmployerView>(observer, "employer.audit");
        var space = Read<CommonsView>(observer, "commons.audit");
        var social = town.Society is not null;
        var encounters = social ? Read<EncounterView>(observer, "encounters.audit") : null;
        var ledgers = people.Select(p =>
        {
            var client = app.Client(p.Member("director"));
            return new
            {
                p.Name, Account = Read<Accounts>(client, "commerce.audit"),
                World = Read<WorldView>(client, "world.inspect"), Bag = Read<HabitatView>(client, "world.habitat"),
                Body = Read<BodyView>(client, "body.physiology"), Vital = Read<Vitals>(client, "body.check"),
                Transit = Read<TransitView>(client, "transit.audit"), Journal = Read<PersonalJournal>(client, "lc.mind.journal"),
                Contacts = social ? Read<Contact[]>(client, "social.contacts") : [],
                Beliefs = social ? Read<Opinion[]>(client, "lc.mind.opinions") : []
            };
        }).ToArray();
        var expense = ledgers.Sum(p => p.Account.Market!.Spent);
        var wallets = ledgers.Sum(p => p.Account.Balance);
        var economy = town.Environment.Economy!;
        long initial = economy.EmployerFen + residents.Sum(p => p.OpeningFen ?? economy.OpeningFen);
        long Rate(string job) => town.Jobs.Single(j => j.Id == job).PayFen;
        long reserved = employer.Applicants.Where(a => a.Claim.Phase == "Held").Sum(a => Rate(a.Claim.Resource));
        long paid = employer.Payroll.Sum(a => Rate(a.Job) * a.Total);
        if (encounters is not null)
        {
            var jobs = town.Society!.Orders;
            long income = jobs.Sum(j => (long)j.RewardFen * j.Count) - encounters.Orders.Sum(j => j.RemainingFen);
            initial += income;
            long speech = ledgers.Sum(l => l.Contacts.Sum(c => c.Sent));
            long judgments = ledgers.Sum(l => l.Beliefs.Sum(o => o.Count));
            if (ledgers.Sum(l => l.Contacts.Sum(c => c.Heard)) != speech ||
                ledgers.Sum(l => l.Account.Peers!.Shares) != income ||
                ledgers.Sum(l => l.Account.Peers!.Paid - l.Account.Peers.Sold) != 0 ||
                encounters.Orders.Sum(o => (long)o.Done) != encounters.Pairs.Sum(p => p.Jobs) ||
                encounters.Recent.Length != Math.Min(36, encounters.High) ||
                ledgers.Any(l => l.Contacts.Any(c => c.Recent.Length > 8) || l.Beliefs.Any(o => o.Recent.Length > 4)))
                throw new InvalidOperationException("私聊、评价或资金不守恒。");
            foreach (var pair in encounters.Pairs)
            {
                Contact? From(string me, string other)
                {
                    var peers = ledgers.Select(l => l.Name).Where(n => n != me).Order(StringComparer.Ordinal).ToArray();
                    string topic = "person_" + Array.IndexOf(peers, other);
                    return ledgers.Single(l => l.Name == me).Contacts.SingleOrDefault(c => c.Topic == topic);
                }
                var a = From(pair.A, pair.B);
                var b = From(pair.B, pair.A);
                if (pair.Visits == 0 ? a is not null || b is not null :
                    a is null || b is null || a.Heard != b.Sent || a.Sent != b.Heard ||
                    a.Visits != pair.Visits || b.Visits != pair.Visits || a.Named != pair.ToldB || b.Named != pair.ToldA ||
                    a.Jobs != pair.Jobs || b.Jobs != pair.Jobs || a.Trades != pair.Trades || b.Trades != pair.Trades ||
                    !a.Recent.Select(m => (m.Number, m.At, m.Kind, m.Mine, m.Words))
                        .SequenceEqual(b.Recent.Select(m => (m.Number, m.At, m.Kind, !m.Mine, m.Words))))
                    throw new InvalidOperationException("双方可核实的事件序列、互识或共同经历不成对。");
            }
            Console.WriteLine($"social={encounters.High} utterances={speech} impressions={judgments} " +
                $"jobs={encounters.Pairs.Sum(p => p.Jobs)} trades={encounters.Pairs.Sum(p => p.Trades)}");
            if (run.Stop == LifeStop.Horizon && (encounters.High <= 36 || speech == 0 || judgments == 0))
                throw new InvalidOperationException("交互覆盖不足。");
        }
        if (wallets + expense + employer.Cash != initial || employer.Cash < employer.Reserved ||
            employer.Reserved != reserved || employer.Cash + paid != economy.EmployerFen)
            throw new InvalidOperationException("共用资金或工资预留错误。");
        foreach (var p in ledgers)
        {
            var body = p.Body.State;
            long Intake(Func<Goods, int> amount) => p.Bag.Stocks.Sum(s =>
                (long)s.Used * amount(town.Environment.World.Goods.Single(g => g.Id == s.Id)));
            if (Intake(g => g.Water) != body.IngestedWater || Intake(g => g.Energy) != body.IngestedEnergy)
                throw new InvalidOperationException("个人已使用数量和实际摄入不符。");
        }
        foreach (var batch in space.Supplies)
        {
            var goods = town.Environment.World.Goods.Single(g => g.Id == batch.Id);
            long net = ledgers.Select(p => p.Bag.Stocks.Single(x => x.Id == batch.Id))
                .Sum(s => (long)s.Left + s.Used + s.Lost + s.Discarded);
            int held = space.People.Where(p => p.Claim.Resource == batch.Id && p.Claim.Phase == "Held")
                .Sum(p => p.Claim.Units);
            if (held > batch.Left || batch.Taken - batch.Returned != net ||
                batch.Spoiled + net + batch.Left != goods.Count + batch.Added)
                throw new InvalidOperationException("批次与持有量不守恒。");
        }
        Console.WriteLine($"{reverse} {app.Now} stop={run.Stop} {run.Detail} batches={batches} turns={turns} " +
            $"steps={steps} paid={employer.Payroll.Sum(a => a.Total)} spent={expense} wallets={wallets} firm={employer.Cash} " +
            $"taken={space.Supplies.Sum(a => a.Taken)} refill={space.Supplies.Sum(a => a.Added)}");
        if (run.Stop == LifeStop.TurnLimit && run.Batches > 0) continue;
        if (run.Stop != LifeStop.Horizon || app.Now != target || draws.Any(d => d.Count == 0))
            throw new InvalidOperationException($"非正常退出 {run.Stop} {run.Detail}");
        Console.WriteLine(string.Join(" ", draws.Select(x => x.Count)));
        if (encounters is not null)
            return JsonSerializer.SerializeToUtf8Bytes(new { app.Now, turns, batches, steps, events, employer, space, ledgers, encounters });
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            app.Now, turns, batches, steps, events, employer, space,
            ledgers = ledgers.Select(p => new { p.Name, p.Account, p.World, p.Bag, p.Body, p.Vital, p.Transit, p.Journal })
        });
    }
}

/// <summary>每人只接收本人自然语言选项。测试计时与世界时间互相独立。</summary>
sealed class Sampler(int seed, bool social) : TimeProvider, IPlanningCharacter, IMeaningInterpreter
{
    private readonly Random _source = new(seed);
    internal int Count { get; private set; }

    /// <inheritdoc/>
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <inheritdoc/>
    public override long GetTimestamp() => Count * 4L * TimestampFrequency;

    /// <inheritdoc/>
    public Task<RoleDecision> DecideAsync(RoleView view, bool verifying, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        Count++;
        // 复核在办行动与自由选项是两种不同的原窗口。不能把空选项误认为空闲。
        string text;
        if (view.Mode is "engaged" or "resumable")
            text = _source.Next(10) switch
            {
                0 => ActionChoice.Interrupt,
                1 when view.Mode == "resumable" => ActionChoice.Pause,
                _ => ActionChoice.Continue
            };
        else if (verifying) text = "确认这样做";
        else text = view.Choices.Length == 0 ? "先等等" : view.Choices[_source.Next(view.Choices.Length)];
        // 只按可见短语的输入形式补充随机测试数据，不读取联系方式、提案、背包、对方状态或账本。
        if (social && text.EndsWith("说", StringComparison.Ordinal)) text += $"「你好{Count}」";
        else if (social && (text.Contains("报价") || text.Contains("还价") || text.EndsWith("我拿", StringComparison.Ordinal)))
            text += $"「{_source.Next(1, 6)}元」";
        var note = view.Person is { } who
            ? new AgendaEdit("", "keep", "", [], Judgment: new(who, "留待下次接触再看", _source.Next(-1, 2), _source.Next(-1, 2)))
            : null;
        return Task.FromResult(new RoleDecision(text, note));
    }

    /// <inheritdoc/>
    public Task<Meaning> InterpretAsync(MeaningInput input, CancellationToken cancellation) =>
        throw new InvalidOperationException("直接选择时不应额外解释或联网。");
}
