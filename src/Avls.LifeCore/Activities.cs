// ============================================================================
// 模块分层：Domain - LC 行动目录（Avls.LifeCore）
// 文件职责：按装配时已知的提供者查找机会，绑定输入输出契约，并避免把模型输入拼进调用地址。
// ============================================================================

using Avls.Framework;
using Avls.LifeModel;

namespace Avls.LifeCore;

/// <summary>装配方指定的行动提供者。只有确实需要的人才能查询专注，只有不可打断的活动可提前改变世界。</summary>
/// <param name="Name">拥有 offer 和 finish 的插件名。</param>
/// <param name="NeedsFocus">是否需要查询可用专注能力。</param>
/// <param name="StartVerb">需要在开始时立即生效的一个动作，空值表示只在完成时结算。</param>
public sealed record ActivitySource(string Name, bool NeedsFocus = false, string? StartVerb = null);

// 只有内部票据保留提供者及预约凭据。对外传递 Offer 值副本，完成时重新检查世界条件。
internal sealed record Choice(string Provider, Offer Offer);
internal sealed record Activity(Choice Choice, long Due, long Start, string Reservation, Choice? Resume);

internal sealed class Activities(IEnumerable<ActivitySource> providers)
{
    private readonly ActivitySource[] _providers = providers.OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();

    // 装配时同时核对输入字段、返回类型与直接授权。接入新活动不改生命周期状态机。
    internal void Bind(PluginBuilder builder)
    {
        foreach (var (name, needsFocus, startVerb) in _providers)
        {
            builder.RequireQuery<ActorRef, Offer[]>($"{name}.offer");
            builder.RequireCommand<Attempt, Outcome>($"{name}.finish");
            if (needsFocus) builder.Grant("focus", name, Access.Query);
            if (startVerb is not null) builder.RequireCommand<Attempt, long>($"{name}.begin");
        }
    }

    internal Choice[] Available(PluginQueryContext ctx, string actor)
    {
        var options = _providers.SelectMany(p => From(ctx, p.Name, actor)).ToArray();
        if (options.Length is < 1 or > 96 || options.Select(c => c.Offer.Act).Distinct().Count() != options.Length)
            throw new InvalidOperationException("当前行动目录为空、过大、成本非法或存在重复动作。");
        return options;
    }

    private static IEnumerable<Choice> From(PluginQueryContext ctx, string name, string actor)
    {
        foreach (var offer in ctx.Query<Offer[]>($"{name}.offer", new ActorRef(actor)))
        {
            if (offer.Minutes is < 1 or > 720 || offer.Cents < 0 || !Enum.IsDefined(offer.Mode))
                throw new InvalidOperationException("时长、费用或占用方式不合法。");
            yield return new(name, offer);
        }
    }

    // 自动继续只向刚才的同一提供者续办，必须取得新的机会。涨价时让本人重新做决定。
    internal static Choice? Renew(PluginQueryContext ctx, string actor, Choice prior) =>
        From(ctx, prior.Provider, actor).SingleOrDefault(c =>
            c.Offer.Act == prior.Offer.Act && c.Offer.Cents <= prior.Offer.Cents);

    internal Activity Schedule(PluginTransactionContext ctx, string actor, Choice choice, long start, Choice? resume)
    {
        var source = _providers.Single(p => p.Name == choice.Provider);
        if (source.StartVerb == choice.Offer.Act.Verb)
        {
            if (choice.Offer.Mode != ActivityMode.Atomic)
                throw new InvalidOperationException("先行改变世界的动作必须保证到期结算。");
            start = ctx.Invoke<long>($"{source.Name}.begin", new Attempt(actor, choice.Offer.Act, start));
        }
        var due = ctx.Now + TimeSpan.FromMinutes(choice.Offer.Minutes);
        var completion = ctx.ScheduleWork("complete", due, new { actor, start });
        return new(choice, due.Ticks, start, ctx.BindReservation(completion), resume);
    }

    internal static Outcome Settle(PluginTransactionContext ctx, string actor, Activity activity) =>
        ctx.Invoke<Outcome>($"{activity.Choice.Provider}.finish",
            new Attempt(actor, activity.Choice.Offer.Act, activity.Start));
}
