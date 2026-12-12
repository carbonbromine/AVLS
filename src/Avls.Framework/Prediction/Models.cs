// ============================================================================
// 模块分层：Framework - Prediction
// 文件职责：将同一纯模型绑定为区间积分和多阈值预测，所有边界与同刻顺序由内核选择。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Runtime.Scheduling;

namespace Avls.Framework;

/// <summary>只携带符号和业务参数的候选声明。</summary>
/// <param name="At">严格晚于当前时刻且不超过本轮上界。</param>
/// <param name="Transaction">目标名称。</param>
/// <param name="Args">枚举到该项时编码的参数。</param>
public sealed record Prediction(TimeSpan At, string Transaction, object? Args = null);

/// <summary>由同一基线和参数快照构造的纯模型。</summary>
/// <remarks>求解器必须返回首次交叉。非单调模型由实现者证明最早性，框架校验相邻 tick。</remarks>
public interface IIntervalModel
{
    /// <summary>从起始状态求给定时长后的数值。</summary>
    /// <param name="elapsed">非负区间长度。</param>
    /// <returns>有限的状态值。</returns>
    double At(TimeSpan elapsed);

    /// <summary>在正时间内精确求解首个交叉。</summary>
    /// <param name="threshold">有限阈值。</param>
    /// <param name="above">上穿为真，下穿为假。</param>
    /// <param name="limit">最大正时长。</param>
    /// <returns>首次满足条件的 tick 距离，无交叉时为空。</returns>
    TimeSpan? FirstCrossing(double threshold, bool above, TimeSpan limit);
}

internal sealed class LinearModel(double initial, double rate) : IIntervalModel
{
    /// <summary>使用同一计算式积分，避免预测与实际积分的舍入差异。</summary>
    /// <param name="elapsed">从基线经过的时长。</param>
    /// <returns>线性变化后的值。</returns>
    public double At(TimeSpan elapsed) => initial + rate * elapsed.TotalSeconds;

    /// <summary>利用线性单调性在整数 tick 区间查找第一个真值。</summary>
    /// <param name="threshold">阈值。</param>
    /// <param name="above">上穿方向。</param>
    /// <param name="limit">本次预测上界。</param>
    /// <returns>区间内的最早交叉或空。</returns>
    public TimeSpan? FirstCrossing(double threshold, bool above, TimeSpan limit)
    {
        bool Reached(long ticks) => above ? At(TimeSpan.FromTicks(ticks)) >= threshold :
            At(TimeSpan.FromTicks(ticks)) <= threshold;
        if (Reached(0) || !Reached(limit.Ticks)) return null;
        long lo = 1, hi = limit.Ticks;
        while (lo < hi)
        {
            long mid = lo + (hi - lo) / 2;
            if (Reached(mid)) hi = mid;
            else lo = mid + 1;
        }
        return TimeSpan.FromTicks(lo);
    }
}

/// <summary>一组按声明顺序枚举的交叉规则，每个模型只安装一个预测器。</summary>
public sealed class Thresholds
{
    private readonly List<(double Level, bool Above, string Name)> _rules = [];
    private readonly Action _check;
    internal Thresholds(Action check) => _check = check;

    private Thresholds Add(double threshold, string transaction, bool above)
    {
        _check();
        if (!double.IsFinite(threshold)) throw new ArgumentOutOfRangeException(nameof(threshold));
        _rules.Add((threshold, above, transaction));
        return this;
    }

    /// <summary>从严格高于变成小于或等于阈值时触发。</summary>
    /// <param name="threshold">阈值。</param>
    /// <param name="transaction">允许预测的无参动作。</param>
    /// <returns>本规则组。</returns>
    public Thresholds OnCrossBelow(double threshold, string transaction) => Add(threshold, transaction, false);

    /// <summary>从严格低于变成大于或等于阈值时触发。</summary>
    /// <param name="threshold">阈值。</param>
    /// <param name="transaction">允许预测的无参动作。</param>
    /// <returns>本规则组。</returns>
    public Thresholds OnCrossAbove(double threshold, string transaction) => Add(threshold, transaction, true);

    internal void Validate(Bindings table, string id)
    {
        foreach (var rule in _rules)
        {
            var tx = table.Find(Bindings.Full(id, rule.Name), false)?.Transaction;
            if (!tx.HasValue || !tx.Value.Permissions.HasFlag(TransactionPermissions.Predictable))
                throw new InvalidOperationException("预测目标不存在或不允许预测。");
        }
    }

    internal IEnumerable<Prediction> Solve(IIntervalModel model, TimeSpan now, TimeSpan horizon)
    {
        foreach (var (level, above, name) in _rules)
        {
            bool Reached(TimeSpan t) => above ? model.At(t) >= level : model.At(t) <= level;
            if (Reached(default)) continue;
            if (model.FirstCrossing(level, above, horizon - now) is not { } delta) continue;
            if (delta.Ticks <= 0 || delta > horizon - now || !Reached(delta) || Reached(delta - TimeSpan.FromTicks(1)))
                throw new InvalidOperationException("模型没有返回合法的交叉 tick。");
            yield return new(now + delta, name);
        }
    }
}

/// <summary>将领域声明适配到既有时间边界阶段，不单独调度工作。</summary>
public sealed partial class PluginBuilder
{
    /// <summary>按每秒速率注册线性演化和阈值集合。</summary>
    /// <param name="state">本插件的浮点状态。</param>
    /// <param name="ratePerSecond">只从区间起点读取参数的纯函数。</param>
    /// <returns>可继续声明的阈值组。</returns>
    public Thresholds Linear(StateRef<double> state, Func<PluginReadContext, double> ratePerSecond) =>
        Model(state, (view, value) => new LinearModel(value, ratePerSecond(view)));

    /// <summary>为同一状态绑定自定义积分和精确求解器。</summary>
    /// <param name="state">模型状态。</param>
    /// <param name="create">依据相同基线构造纯模型，不能读取草稿中的其他演化结果。</param>
    /// <returns>配套的交叉规则。</returns>
    public Thresholds Model(StateRef<double> state, Func<PluginReadContext, double, IIntervalModel> create)
    {
        Open();
        var rules = new Thresholds(Open);
        _bind.Add((_, table, _) =>
        {
            if (table.State(Bindings.Full(Id, state.Name))?.Symbol != state)
                throw new InvalidOperationException("模型未绑定本地状态。");
            rules.Validate(table, Id);
        });
        Predict((view, horizon) => rules.Solve(create(view, view.States.Get(state)), view.Now, horizon));
        _bind.Add((kernel, table, owner) => kernel.RegisterEvolution(owner, (ctx, interval) =>
        {
            // 预测器和演化器都从原根读取，即使参数已被先执行的演化器改写，积分仍然一致。
            var baseline = new ReadStates(table, Id, ctx.ReadBefore, ctx.CanRead, () => ctx.BeforeNow, ctx.FailProtocol);
            var model = create(new(table, Id, baseline, default), baseline.Get(state));
            new PluginTransactionContext(table, Id, ctx).States.Set(state, model.At(interval.Duration));
        }));
        return rules;
    }

    /// <summary>安装只读预测器，候选逐个进入内核的完整校验。</summary>
    /// <param name="predictor">接收基线及绝对预测上界。</param>
    public void Predict(Func<PluginReadContext, TimeSpan, IEnumerable<Prediction>> predictor)
    {
        Open();
        _bind.Add((kernel, table, owner) => kernel.RegisterPrediction(owner, (state, _, horizon) =>
            predictor(new(table, Id, state), TimeSpan.FromTicks(horizon.Ticks)).Select(p =>
            {
                var tx = table.Find(Bindings.Full(Id, p.Transaction), false)?.Transaction ??
                    throw new InvalidOperationException("预测目标没有绑定。");
                return PredictionCandidate.Create(new(p.At.Ticks), tx, ContractJson.EncodeArguments(p.Args));
            })));
    }

    /// <summary>在正区间起点基线上积分。</summary>
    /// <param name="handler">使用 GetBefore 读取的同步演化回调。</param>
    public void Evolve(Action<PluginTransactionContext, TimeSpan> handler)
    {
        Open();
        _bind.Add((k, table, owner) => k.RegisterEvolution(owner, (ctx, interval) =>
            handler(new(table, Id, ctx), interval.Duration)));
    }

    /// <summary>预测动作之后读取当前草稿并协调。</summary>
    /// <param name="handler">本所有者的同步协调动作。</param>
    public void Coordinate(Action<PluginTransactionContext, TimeSpan> handler)
    {
        Open();
        _bind.Add((k, table, owner) => k.RegisterBoundaryCoordination(owner, (ctx, interval) =>
            handler(new(table, Id, ctx), interval.Duration)));
    }

    /// <summary>注册只读最终约束，初始根同样必须通过。</summary>
    /// <param name="check">在不变量被破坏时抛出异常。</param>
    public void Constraint(Action<PluginReadContext> check)
    {
        Open();
        _bind.Add((k, table, owner) => k.RegisterConstraint(Id, v => check(new(table, Id, v.Current)), owner));
    }
}
