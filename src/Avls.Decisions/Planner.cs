// ============================================================================
// 模块分层：Adapter - 离线目标规划（Avls.Decisions）
// 文件职责：为每种需要比较直接使用、取用、搜寻、询问、购买和移动等路径，只提交首步，并在下一次感知后重算。
// ============================================================================

using Avls.LifeModel;

namespace Avls.Decisions;

/// <summary>可检查的候选路径。只有第一步来自真实机会，其余步骤是有条件的个人预期。</summary>
/// <param name="Purpose">目标用途。</param>
/// <param name="Score">目标价值减预计成本，越高越优先。</param>
/// <param name="First">当前可尝试的第一步。</param>
/// <param name="Then">达成目标还需要什么，没有后续假设时为空。</param>
/// <param name="Belief">当事人对该目标的解释，不是对结局的预言。</param>
public sealed record Plan(string Purpose, int Score, Offer First, string Then, string Belief);

/// <summary>离线可复现的基线，和外部模型一样只接触人物视角。目标与实现手段分开扩展。</summary>
/// <remarks>计划最远推演到下一处地标、获得物品并使用。未观察过的中间步骤绝不提交或写成经历。</remarks>
public sealed class Planner : IPolicy
{
    /// <summary>列出目标与路径的有序比较，适合做消融和调试。</summary>
    /// <param name="view">人物当前视角。</param>
    /// <returns>按收益降序和稳定动作参数排序的候选。</returns>
    public static Plan[] Rank(Perspective view)
    {
        var situation = new Situation(view);
        var routes = new Routes(situation);
        return new Goals(situation).Current().SelectMany(routes.For).Concat(routes.Housekeeping())
            .OrderByDescending(p => p.Score).ThenBy(p => p.First.Minutes)
            .ThenBy(p => p.First.Act.Verb, StringComparer.Ordinal).ThenBy(p => p.First.Act.Target, StringComparer.Ordinal)
            .ThenBy(p => p.First.Act.Where, StringComparer.Ordinal).ToArray();
    }

    /// <summary>采用收益最高路径的首步，下一次选择不沿用陈旧的后续动作。</summary>
    /// <param name="view">当前人物视角。</param>
    /// <param name="cancellationToken">外部停止令牌。</param>
    /// <returns>可复核的离线意图及得分说明。</returns>
    public ValueTask<Proposal> ChooseAsync(Perspective view, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var best = Rank(view).First();
        bool repeated = view.Memories.Any(m => m.Kind == MemoryKind.Belief && m.Text == best.Belief &&
            view.At - m.At < 20 * TimeSpan.TicksPerMinute);
        return ValueTask.FromResult(new Proposal(new(best.First.Act, repeated ? "" : best.Belief), "planner",
            $"{PromptComposer.Purpose(best.Purpose)}得分 {best.Score} {best.Then}".TrimEnd()));
    }
}

internal sealed class Routes(Situation s)
{
    private readonly Perspective _view = s.View;

    internal IEnumerable<Plan> For(Goal goal)
    {
        foreach (var option in _view.Offers)
        {
            if (option.Cents > _view.Cash) continue;
            if (option.Act.Verb == "move")
            {
                if (Travel(goal, option) is { } journey) yield return journey;
                continue;
            }
            if (option.Purpose != goal.Purpose || s.Experienced("broken", option.Act.Target, 180)) continue;
            if (option.Act.Verb is "ask" or "buy" or "search" && s.Available(goal.Purpose))
                continue;
            if (Local(goal, option) is { } plan) yield return plan;
        }
    }

    private Plan? Local(Goal goal, Offer option)
    {
        string purpose = goal.Purpose;
        Plan Path(int cost, string next = "") => new(purpose, goal.Value - cost, option, next, goal.Belief);

        // 1. 不把一次查找未果当作不存在。短期降低重试意愿，允许人物换途径获取同一种用途。
        bool tried = option.Act.Verb == "search" &&
            (s.Experienced("miss", option.Act.Target, 90, option.Act.Where) || _view.Memories.Any(m =>
                m is { Kind: MemoryKind.Reflection, Event: "scarce" } && m.Reference == option.Act.Target &&
                m.Where == option.Act.Where && _view.At - m.At < 3 * TimeSpan.TicksPerDay));
        bool trouble = s.Recent("full", 60, purpose) || s.Recent("short", 60, purpose);
        bool willing = s.Traits.Kindness + _view.Self.Trust >= 100;
        return option.Act.Verb switch
        {
            "take" or "swap" => Path(2, "拿到后再使用"),
            "search" when !tried && purpose != "warm" && option.Act.Where != "box" => Path(13, "若找到，取出后使用"),
            "ask" when !s.Recent("asked", 90, purpose) && !s.Recent("loan", 60, purpose) &&
                purpose != "warm" && !s.WaitingForReply() =>
                Path(38 - s.Traits.Sociability / 3 - _view.Self.Trust / 12, "等对方同意，借到后再使用"),
            "buy" when !trouble => Path(5 + option.Cents * 10 / Math.Max(1, _view.Cash), "若成交，从背包取出再使用"),
            "order" => Path(6, "等餐食送到，再取一份来吃"),
            "lend" when willing => Path(0),
            "decline" => Path(3),
            "ask" or "buy" or "search" or "lend" => null,
            _ => Path(option.Cents > 0 ? 3 : 0)
        };
    }

    private Plan? Travel(Goal goal, Offer option)
    {
        // 2. 路线依据公共地标和本人过去的收纳经历。远端库存、当前是否仍有此物一概未知。
        string destination = option.Act.Target;
        string purpose = goal.Purpose;
        if (purpose == destination) return new(purpose, goal.Value - 3, option, "", goal.Belief);
        if (purpose == "warm") return null;
        // 即使能立刻出发，也要看抵达后还来不来得及。身边已有可用物品时，不去别处重复采购。
        var arrival = s.Time + TimeSpan.FromMinutes(option.Minutes);
        if (purpose == "work" && !OfficeHours.CanWork(arrival, 6) ||
            purpose == "food" && destination == "office" && !OfficeHours.ServesMeals(arrival) ||
            purpose == "nature" && arrival.Hours >= 19 || purpose == "leisure" && arrival.Hours >= 21)
            return null;
        if (s.Available(purpose)) return null;
        if (destination == "home" && s.Last("stored", purpose) > s.Last("take", purpose))
            return new(purpose, goal.Value - 9, option, "记得曾放进药箱，回去确认", "我记得家里可能有，回去看看。");
        var place = _view.Scene.Map.Single(p => p.Id == destination);
        if (!place.Services.Any(x => x.Purpose == purpose && x.FromCents <= _view.Cash)) return null;
        if (s.Recent("arrive", destination == "shop" ? 180 : 35, destination)) return null;
        if (destination == "shop" && (_view.Cash == 0 || s.Recent("soldout", 3 * 1440, purpose) || s.Recent("full", 60, purpose) ||
            s.Recent("short", 60, purpose))) return null;
        return new(purpose, goal.Value - 12 - option.Minutes / 2, option,
            destination == "shop" ? "到店后看货和报价，若合适再买" : "到达后重新观察", goal.Belief);
    }

    internal IEnumerable<Plan> Housekeeping()
    {
        if (!s.IllAtEase())
            foreach (var remove in _view.Offers.Where(o => o.Act.Verb == "take" &&
                _view.Scene.Items.Any(i => i.Id == o.Act.Target && i.Container == "worn")))
                yield return new("tidy", 76, remove, "", "现在可以脱掉外套了。");
        // 真实借物优先归还。占着手时可暂存，归还和存放都要从当下可执行的目录选择。
        foreach (var o in _view.Offers.Where(o => o.Purpose is "return" or "tidy"))
        {
            var item = _view.Scene.Items.Single(i => i.Id == o.Act.Target);
            bool done = item.Purpose switch
            {
                "measure" => s.Checked() || !s.IllAtEase(),
                "warm" => !s.IllAtEase(),
                // 长时间分开后重新遇见物主，归还机会仍在。刚拿到的书留出一段实际使用时间。
                "leisure" => s.Recent("relaxed", 60) || o.Purpose == "return" &&
                    !s.Experienced("borrow", item.Id, 60) && !s.Experienced("shared", item.Id, 60),
                _ => false
            };
            if (s.Experienced("broken", item.Id, 180)) done = true;
            if (o.Purpose == "return" && done && !s.Recent("unavailable", 20))
                yield return new("return", 151, o, "", "借来的东西要还。");
            if (o.Act.Where == "box" && item.Purpose == "measure" && done && s.Traits.Diligence >= 50)
                yield return new("tidy", 103, o, "", "收进药箱，下回好找。");
            if (o.Act.Where == "bag" && done)
                yield return new("tidy", 98, o, "", "");
        }
    }
}
