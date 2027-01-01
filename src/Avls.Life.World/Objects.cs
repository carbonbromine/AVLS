// ============================================================================
// 模块分层：Domain / World（Avls.Life.World）
// 文件职责：从真实可达性生成局部机会，按同一规则重验开始和足额完成的操作。
// ============================================================================

using System.ComponentModel;
using System.Globalization;
using Avls.Framework;
using Avls.Life.Mind;
using Avls.Life.Participation;

namespace Avls.Life.World;

public sealed partial class WorldPlugin
{
    // 这个判定只使用物理事实，不读取提示文字、显示名称或角色的预测耗时。
    private readonly record struct LocalItem(Goods Goods, Stock Stock, string Here, TimeSpan Now, long Age, int FreeGrams,
        bool Public = false, bool InUse = false)
    {
        internal bool Held => Stock.Location == "bag";
        internal bool Reachable => Stock.Found && (Held || Stock.Location == Here);
        internal bool Expired => Goods.LifeMinutes > 0 && Age >= Goods.LifeMinutes * Minute;
        internal bool Open => Goods.Hours?.Open(Now) ?? true;
        internal bool Fits => Weight(Goods, Stock) <= FreeGrams;
        internal bool AtSeller => Stock.Shelf is not null && Stock.Found && Goods.Site == Here;
        internal bool CanAdd => (Held || Stock.Left == 0) && Stock.Left < 100 && Goods.Grams <= FreeGrams;

        internal int? Seconds(string action)
        {
            if (action is "buy" or "serve")
            {
                if (!AtSeller || Expired || !Open || Stock.Shelf!.Remaining == 0) return null;
                if (action == "serve") return Goods.Portable ? null : Goods.Seconds;
                return Goods.Portable && CanAdd ? Goods.PickupSeconds ?? 30 : null;
            }
            if (!Reachable) return null;
            if (Expired) return action == "discard" && Goods.Portable && Stock.Lost > 0 && Here != "enroute" ? 30 : null;
            if (Goods.Price is null && !Open || Stock.Left == 0) return null;
            return action switch
            {
                "consume" when Goods.Water + Goods.Energy > 0 => Goods.Seconds,
                "carry" when !Held && Goods.Portable && Fits && !InUse => 30,
                "store" when Held && Here != "enroute" => 30,
                _ => null
            };
        }
    }

    private static bool CanSurvey(string here, bool searched) => here != "enroute" && !searched;

    private static Possibility Option(string key, string target, string phrase, int seconds) =>
        new(key, target, phrase, Estimate: new(null, seconds * TimeSpan.TicksPerSecond));

    private static string Weather(int climate) => climate switch
    {
        -2 => "很冷", -1 => "偏凉", 1 => "有点热", 2 => "很热", _ => "温度适宜"
    };

    private Impression Scene(string here, TimeSpan now, bool searched, int grams, int neighbours)
    {
        var place = Layout.Places.SingleOrDefault(p => p.Id == here);
        var (climate, quiet) = Exposure(here, now);
        string setting = place is null ? "我还在路上" : $"我在{place.Name}";
        string light = Day(now) ? "白天" : "夜里";
        string noise = quiet ? "安静" : "嘈杂";
        string baggage = grams == 0 ? "" : $"随身东西有{grams}克。";
        string nearby = place is not null && neighbours > 0 ? $"附近还有{neighbours}人。" : "";
        string survey = place is not null && searched ? "这一带已经仔细看过了。" : "";
        Possibility[] actions = !CanSurvey(here, searched) ? [] :
            [Option("survey", here, "仔细查看周围", Layout.SurveySeconds)];
        return new("surroundings", 0, $"{Layout.Background}{setting}，现在是{light}，{Weather(climate)}，周围{noise}。" +
            $"{place?.Description}{baggage}{survey}{nearby}",
            50, Perception.UntilChanged, actions);
    }

    // 只投影手边实物。未查找、远方和已耗尽的普通物品都没有线索，不能由角色选择。
    private static Impression? Nearby(LocalItem item)
    {
        var held = PersonalItem(item);
        return item.AtSeller ? AtCounter(item, held) : held;
    }

    // 买到手后，单份用途、剩余份数和存放位置与商店是否仍然营业完全分开。
    private static Impression? PersonalItem(LocalItem item)
    {
        var g = item.Goods;
        var s = item.Stock;
        if (!item.Reachable || s.Shelf is not null && s.Left + s.Lost == 0) return null;
        if (item.Expired)
        {
            if (s.Lost == 0 || !g.Portable) return null;
            string place = item.Held ? "随身带的" : "这里的";
            Possibility[] cleanup = item.Seconds("discard") is { } duration ?
                [Option("discard", g.Id, $"丢弃变质的{g.Name}", duration)] : [];
            return new(Topic(g), 0, $"{place}{g.Name}已变质，仍有{Weight(g, s)}克。", 50, Perception.UntilChanged, cleanup);
        }
        string schedule = g.Price is null && g.Hours is { } h ? $"每天{h.Opens}点至{h.Closes}点开放。" : "";
        if (g.Price is null && !item.Open)
            return new(Topic(g), 0, $"{g.Name}现在没有开放。{schedule}", 34, Perception.UntilChanged, []);
        if (s.Left == 0 && item.Public && item.InUse)
            return new(Topic(g), 0, $"{g.Name}有人正在用，暂时没有空余。", 40, Perception.UntilChanged, []);
        if (s.Left == 0 && item.Public && !g.Portable && g.RefillMinutes == 0)
            return new(Topic(g), 0, $"{g.Name}已经用完了。", 35, Perception.UntilChanged, []);
        if (s.Left == 0)
            return g.RefillMinutes == 0 ? null :
                new(Topic(g), 0, $"{g.Name}眼下用完了，过些时候还会补充。", 30, Perception.UntilChanged, []);

        int weight = Weight(g, s);
        List<Possibility> actions = [];
        void Offer(string action, string phrase)
        {
            if (item.Seconds(action) is { } seconds) actions.Add(Option(action, g.Id, phrase, seconds));
        }
        Offer("consume", g.Use);
        Offer("store", $"把{g.Name}放在这里");
        Offer("carry", $"带上{g.Name}");

        string where = item.Held ? "随身带着" : "这里有";
        string size = g.Portable ? $"共{weight}克。" : "只能在这里用。";
        string use = g.Water > 0 && g.Energy > 0 ? "能解渴也能充饥。" :
            g.Water > 0 ? "能解渴。" : g.Energy > 0 ? "能充饥。" : g.Tool is { } tool ? $"可作{tool}。" : "";
        string limit = !item.Held && g.Portable && !item.Fits ? "现在装不下。" : "";
        string life = g.LifeMinutes > 0 ? "不耐久放。" : "";
        return new(Topic(g), 0, $"{where}{g.Name}，还剩{s.Left}份，{size}{use}{limit}{life}{schedule}", 48,
            Perception.UntilChanged, [.. actions]);
    }

    // 库存变化先更新身体的物理输入，再只替换本次确实变化的主观主题。远端补给不能唤醒角色。
    private void Refresh(PluginTransactionContext ctx, Habitat layout)
    {
        var here = ctx.States.Get(_here);
        var stocks = ctx.States.Get(_stocks);
        if (_member is not null) ShowBag(ctx, stocks);
        if (_workSites.Length > 0)
        {
            string present = _workSites.Contains(here) ? here : "";
            if (present != ctx.States.Get(_presence))
            {
                ctx.States.Set(_presence, present);
                ctx.Invoke(new("commerce.presence"));
            }
        }
        if (_workTools.Length > 0)
        {
            var tools = CarriedTools(stocks);
            if (!tools.SequenceEqual(ctx.States.Get(_equipment)))
            {
                ctx.States.Set(_equipment, tools);
                ctx.Invoke(new("commerce.equipment"));
            }
        }
        int grams = Load(stocks);
        var (climate, quiet) = Exposure(here, ctx.Now);
        if (ctx.States.GetBefore(_here) != here || ctx.States.Get(_grams) != grams ||
            ctx.States.Get(_quiet) != quiet || ctx.States.Get(_climate) != climate)
        {
            ctx.States.Set(_climate, climate);
            ctx.States.Set(_quiet, quiet);
            ctx.States.Set(_grams, grams);
            ctx.Invoke(new("body.locate"));
        }
        long age = ctx.Now.Ticks - ctx.States.Get(_started);
        var pool = Pool(ctx.States);
        if (pool is not null) NoticeReturns(ctx, stocks, pool, here);
        var claim = _counter?.Read(ctx.States);
        List<Impression> next = [Scene(here, ctx.Now, ctx.States.Get(_searched).Contains(here), grams, ctx.States.Get(_nearby))];
        for (int i = 0; i < stocks.Length; i++)
            if (Nearby(InReach(ctx, layout.Goods[i], stocks[i], here, age, layout.BagGrams - grams, pool, claim))
                is { } item) next.Add(item);
        if (_member is not null) RememberArticles(ctx, next);
        var prior = ctx.States.Get(_visible);
        long version = ctx.States.Get(_revision);
        foreach (var old in prior.Where(o => next.All(n => n.Topic != o.Topic)))
            ctx.Convey(new(old.Topic, checked(++version), "", 0, 0, []));
        foreach (var current in next)
        {
            var old = prior.SingleOrDefault(p => p.Topic == current.Topic);
            if (old is not null && old.Text == current.Text && old.Salience == current.Salience &&
                old.Options.SequenceEqual(current.Options)) continue;
            ctx.Convey(current with { Version = checked(++version) });
        }
        if (version == ctx.States.Get(_revision)) return;
        ctx.States.Set(_revision, version);
        ctx.States.Set(_visible, [.. next]);
    }

    // 下单与收尾都从当前真值重建机会。尤其在失效和完成同刻时，即使预测回调顺序颠倒也不得摄入。
    private int? RequiredSeconds(PluginTransactionContext ctx, string action, string target)
    {
        var here = ctx.States.Get(_here);
        long start = ctx.States.Get(_started);
        if (start < 0) return null;
        if (action == "survey")
            return here == target && CanSurvey(here, ctx.States.Get(_searched).Contains(here)) ? Layout.SurveySeconds : null;
        int index = Array.FindIndex(Layout.Goods, g => g.Id == target);
        if (index < 0) return null;
        var item = InReach(ctx, Layout.Goods[index], ctx.States.Get(_stocks)[index], here, ctx.Now.Ticks - start,
            Layout.BagGrams - ctx.States.Get(_grams), Pool(ctx.States), _counter?.Read(ctx.States));
        return item.Seconds(action);
    }

    private EffectResult Begin(PluginTransactionContext ctx, string action, string target, long key)
    {
        if (RequiredSeconds(ctx, action, target) is not { } seconds) return EffectResult.Declined;
        if (action is "buy" or "serve" && !_payment.Check(ctx, Layout.Goods.Single(g => g.Id == target).Price!, key))
            return EffectResult.Declined;
        // 只有提供方拼接内部票据。离开再回来也已经是另一次到访，旧操作不能跨位置兑现。
        string ticket = $"{action}:{target}:" + ctx.States.Get(_visit).ToString(CultureInfo.InvariantCulture);
        var began = _handling.Begin(ctx, ticket, key, TimeSpan.FromSeconds(seconds));
        if (began.Status == "Started") Request(ctx, action, target, key);
        return began;
    }

    [Transaction("survey", Description = "查看当前地点"), Export]
    private EffectResult Survey(PluginTransactionContext ctx, [Description("原地点")] string target,
        [Description("原尝试")] long operationKey) => Begin(ctx, "survey", target, operationKey);

    [Transaction("consume", Description = "摄入手边一份物品"), Export]
    private EffectResult Consume(PluginTransactionContext ctx, [Description("原批次")] string target,
        [Description("原尝试")] long operationKey) => Begin(ctx, "consume", target, operationKey);

    [Transaction("carry", Description = "携带整批剩余物件"), Export]
    private EffectResult Carry(PluginTransactionContext ctx, [Description("原批次")] string target,
        [Description("原尝试")] long operationKey) => Begin(ctx, "carry", target, operationKey);

    [Transaction("store", Description = "在当地放下随身物件"), Export]
    private EffectResult Store(PluginTransactionContext ctx, [Description("原批次")] string target,
        [Description("原尝试")] long operationKey) => Begin(ctx, "store", target, operationKey);

    [Transaction("discard", Description = "丢弃已变质的物件"), Export]
    private EffectResult Discard(PluginTransactionContext ctx, [Description("原批次")] string target,
        [Description("原尝试")] long operationKey) => Begin(ctx, "discard", target, operationKey);

    [Transaction("interrupt", Description = "放弃尚未完成的操作"), Export]
    private bool Interrupt(PluginTransactionContext ctx, [Description("原会话")] string sessionId,
        [Description("原尝试")] long operationKey)
    {
        if (!_handling.Interrupt(ctx, sessionId, operationKey)) return false;
        _counter?.Close(ctx, operationKey, false);
        return true;
    }

    [Transaction("finish", Modes = Access.Predict)]
    private void Finish(PluginTransactionContext ctx)
    {
        _handling.Finish(ctx, (ticket, key, _) => Complete(ctx, ticket, key));
        _counter?.Expire(ctx);
    }

    private bool Complete(PluginTransactionContext ctx, string ticket, long key)
    {
        var tokens = ticket.Split(':');
        string action = tokens[0], target = tokens[1];
        if (tokens[2] != ctx.States.Get(_visit).ToString(CultureInfo.InvariantCulture) ||
            RequiredSeconds(ctx, action, target) is null) return false;
        var stocks = ctx.States.Get(_stocks);
        if (action == "survey")
        {
            ctx.States.Set(_searched, [.. ctx.States.Get(_searched), target]);
            var pool = Pool(ctx.States);
            for (int i = 0; i < stocks.Length; i++)
                if ((pool?[i].Site ?? stocks[i].Location) == target &&
                    (pool is null || !Layout.Goods[i].Portable || Layout.Goods[i].Price is not null ||
                     pool[i].Available + pool[i].Held > 0))
                    stocks[i] = stocks[i] with { Found = true };
        }
        else
        {
            int i = Array.FindIndex(stocks, s => s.Id == target);
            var g = Layout.Goods[i];
            var s = stocks[i];
            if (_counter is not null && (action is "buy" or "serve" ||
                g.Price is null && s.Left == 0 && action is "consume" or "carry"))
            {
                if (!SharedUse(ctx, key, action, g, s, out stocks[i])) return false;
            }
            else if (_counter is not null && action == "store" && g.Price is null)
            {
                Cross(ctx, key, g, -s.Left);
                stocks[i] = s with { Location = ctx.States.Get(_here), Left = 0, Added = s.Added - s.Left };
            }
            else if (action is "buy" or "serve")
            {
                if (!Trade(ctx, g, s, key, out stocks[i])) return false;
            }
            else if (action == "consume")
            {
                // 同根摄入失败时留下原物。后续投影失败则身体和库存一起回滚。
                if (!ctx.Invoke(new("body.intake"), new Intake(g.Water, g.Energy)).Result.GetBoolean()) return false;
                stocks[i] = s with { Left = s.Left - 1, Used = checked(s.Used + 1) };
            }
            else if (action == "discard")
                stocks[i] = s with { Lost = 0, Discarded = s.Discarded + s.Lost };
            else stocks[i] = s with { Location = action == "carry" ? "bag" : ctx.States.Get(_here) };
        }
        ctx.States.Set(_stocks, stocks);
        Describe(ctx);
        return true;
    }
}
