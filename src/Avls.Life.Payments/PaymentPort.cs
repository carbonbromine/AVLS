// ============================================================================
// 模块分层：Domain / Payments（Avls.Life.Payments）
// 文件职责：定义固定报价、询付与交付凭证，避免领域提供者读取账户或依赖记账实现。
// ============================================================================

using Avls.Framework;

namespace Avls.Life.Payments;

/// <summary>受信宿主装配的一份固定报价。相同收款方可以对应多个独立项目。</summary>
/// <param name="Code">稳定的价目编号，仅用于内部核对。</param>
/// <param name="Seller">可向本人显示的收款方名称。</param>
/// <param name="Fen">单份价款，按整数分表示。</param>
public sealed record Price(string Code, string Seller, int Fen)
{
    /// <summary>验证编号、公开名称和价款的边界。</summary>
    /// <exception cref="ArgumentException">任一字段不符合报价约定。</exception>
    public void Validate()
    {
        if (Code is not { Length: > 0 and <= 32 } || !Code.All(char.IsAsciiLetterOrDigit) ||
            Seller is not { Length: > 0 and <= 12 } || !Seller.All(char.IsLetterOrDigit) || Fen is < 1 or > 10000000)
            throw new ArgumentException("价目编号、收款方或单价无效。");
    }

    /// <summary>将单次实际价款放进可见做法，确认时仍能辨认这笔代价。</summary>
    /// <param name="phrase">提供者给出的具体动作。</param>
    /// <returns>不含编号或模型可改写的付款参数。</returns>
    public string Describe(string phrase) => FormattableString.Invariant($"花{Fen / 100m:0.00}元{phrase}");
}

/// <summary>付款方只接收已登记的编号和 Activity 原尝试键。此处没有金额输入。</summary>
/// <param name="Code">受信提供者选定的报价编号。</param>
/// <param name="OperationKey">原操作的唯一键。</param>
public sealed record Charge(string Code, long OperationKey);

/// <summary>提供者发布的最近一次实际交付，与记账方的扣款相互核对。</summary>
/// <param name="Code">已交付的项目编号。</param>
/// <param name="OperationKey">交付所依据的尝试，零表示尚未交付。</param>
public sealed record PaidDelivery(string Code, long OperationKey);

/// <summary>每个收费插件保有一个端口。免费场景既不注册状态也不依赖收款命令。</summary>
/// <remarks>账本验证同一根的付款与交付，提供者还须验证其具体业务效果。任一环缺失都不能提交。</remarks>
public sealed class PaymentPort
{
    private readonly StateRef<PaidDelivery> _issued = StateRef.Define<PaidDelivery>("issued", new("", 0));
    private readonly Price[] _prices;

    /// <summary>冻结当前提供者的全部收费项目。</summary>
    /// <param name="prices">不含免费项目的公开报价。</param>
    public PaymentPort(IEnumerable<Price> prices)
    {
        _prices = prices.OrderBy(p => p.Code, StringComparer.Ordinal).ToArray();
        foreach (var p in _prices) p.Validate();
        if (_prices.DistinctBy(p => p.Code).Count() != _prices.Length)
            throw new ArgumentException("同一提供者的报价编号不能重复。", nameof(prices));
    }

    /// <summary>供宿主向账户所有者登记报价。修改返回数组不会影响实际价格。</summary>
    /// <value>按稳定编号排列的副本。</value>
    public Price[] Prices => [.. _prices];

    /// <summary>为记账插件提供只读价表和交付凭据，注册仅限内部调用的支付契约。</summary>
    /// <param name="builder">当前业务插件的声明作用域。</param>
    public void Register(PluginBuilder builder)
    {
        if (_prices.Length == 0) return;
        var posted = StateRef.Define<Price[]>("posted", _prices);
        builder.RegisterState(posted);
        builder.RegisterState(_issued);
        builder.GrantRead(posted, "commerce");
        builder.GrantRead(_issued, "commerce");
        builder.RequireCommand<Charge, bool>("commerce.check");
        builder.RequireCommand<Charge, bool>("commerce.pay");
    }

    /// <summary>只核对支付能力。余额不足时账本可以签发拒付通知，绝不预扣或发放物品。</summary>
    /// <param name="ctx">当前受保护的业务帧。</param>
    /// <param name="price">本次使用的原始价目。</param>
    /// <param name="key">原尝试键。</param>
    /// <returns>当刻是否足额，不构成后续时刻的授权。</returns>
    public bool Check(PluginTransactionContext ctx, Price price, long key) =>
        _prices.Contains(price) && ctx.Invoke(new("commerce.check"), new Charge(price.Code, key)).Result.GetBoolean();

    /// <summary>同一次提交内已经完成询付与实物条件复核。若业务结果与记账发生分歧，整根回滚。</summary>
    /// <param name="ctx">正在交付的业务帧。</param>
    /// <param name="price">已经冻结且刚核对过的价目。</param>
    /// <param name="key">同一已发放尝试键。</param>
    public void Deliver(PluginTransactionContext ctx, Price price, long key)
    {
        if (!_prices.Contains(price) || !ctx.Invoke(new("commerce.pay"), new Charge(price.Code, key)).Result.GetBoolean())
            throw new InvalidOperationException("已复核的交付与扣款不一致。");
        ctx.States.Set(_issued, new(price.Code, key));
    }

    /// <summary>在提交前核对本根新增的交付。业务方需用实际库存或出发事实印证。</summary>
    /// <param name="ctx">本次转换的前后快照。</param>
    /// <returns>本根的交付，未收费时为空。</returns>
    public PaidDelivery? Change(TransitionContext ctx) => _prices.Length == 0 ||
        ctx.Before.Get(_issued) == ctx.Current.Get(_issued) ? null : ctx.Current.Get(_issued);
}
