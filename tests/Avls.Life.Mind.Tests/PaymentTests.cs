// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：以独立收费测试插件隔离核验登记价目、跨插件提交校验和原尝试键防重。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Commerce;
using Avls.Life.Dm;
using Avls.Life.Memory;
using Avls.Life.Mind;
using Avls.Life.Payments;
using Avls.MindLab;

namespace Avls.Life.Mind.Tests;

// 只在测试装配里开放的交易故障注入。故意分开提交付款与交付两侧，检验最终约束。
[Plugin("stand")]
internal sealed partial class TestStand : IAvlsPlugin
{
    internal static Price Rate => new("token", "代办处", 314);
    private readonly StateRef<Price[]> _posted = StateRef.Define<Price[]>("posted", [Rate]);
    private readonly StateRef<PaidDelivery> _issued = StateRef.Define<PaidDelivery>("issued", new("", 0));

    /// <summary>模拟扩展提供者，同样只有账户拥有者可以看见交付凭证。</summary>
    /// <param name="b">测试插件的声明。</param>
    public void Configure(PluginBuilder b)
    {
        b.GrantRead(_posted, "commerce");
        b.GrantRead(_issued, "commerce");
        b.RequireCommand<Charge, bool>("commerce.pay");
        b.Grant("attempt", "director", Access.Execute);
    }

    [Transaction("attempt", Modes = Access.Execute, Consumable = true, Description = "测试付款和交付的整根一致性"), Export]
    private bool Attempt(PluginTransactionContext ctx, [Description("故障类型")] string issue,
        [Description("模拟原键")] long operationKey)
    {
        var charge = new Charge(issue == "unknown" ? "absent" : Rate.Code, operationKey);
        if (issue == "missingPayment")
        {
            ctx.States.Set(_issued, new(charge.Code, operationKey));
            return true;
        }
        bool paid = ctx.Invoke(new("commerce.pay"), charge).Result.GetBoolean();
        if (!paid) return false;
        if (issue != "missingDelivery")
            ctx.States.Set(_issued, new(charge.Code, issue == "wrongKey" ? operationKey + 1 : operationKey));
        if (issue == "abort") ctx.Reject("Abort", "模拟收尾失败。");
        return true;
    }
}

/// <summary>不依赖某个场景的收付款边界，验证跨领域提交一致性。</summary>
public sealed class PaymentTests
{
    private static AvlsApplication Create()
    {
        var commerce = new CommercePlugin(LifeAssembly.DefaultJobs, 1200,
            new(1000, [new("stand", [TestStand.Rate])]));
        var builder = AvlsApplication.CreateBuilder().UseManualClock().AddPrincipal("director")
            .AddModelPrincipal("actor", "lc.mind.observe", "lc.dm.intend");
        IAvlsPlugin[] plugins =
        [
            new MindPlugin([new("probe", "a", 100, ["use"]), commerce.Desk, CommercePlugin.ReceiptPort], "probe", "我在这里。"),
            new MemoryPlugin(), new DmPlugin([new("commerce", "desk", "work", "engage", [])]),
            new ActivityPlugin(["lc.dm"], "lc.dm", "probe", [Probe.Action, commerce.EngageAction]),
            new Probe("OK"), commerce, new TestStand()
        ];
        foreach (var p in plugins) builder.AddPlugin(p);
        return builder.Build();
    }

    /// <summary>单方交付、单方扣款、错配和外层撤销都不能留下半笔账。</summary>
    /// <param name="issue">在不同阶段让两侧证据分歧。</param>
    /// <returns>回到原余额，收款方和本人的历史均未增加。</returns>
    [Theory]
    [InlineData("missingDelivery")]
    [InlineData("missingPayment")]
    [InlineData("wrongKey")]
    [InlineData("abort")]
    public async Task FailureRollsBackBothSides(string issue)
    {
        await using var app = Create();
        await app.StartAsync();
        var driver = app.Client("director");
        var attempt = await driver.ExecuteAsync(new("stand.attempt"), new { issue, operationKey = 7L });
        Assert.Equal(issue == "abort" ? CallStatus.Rejected : CallStatus.Faulted, attempt.Status);
        var after = driver.Query(new("commerce.audit")).Result.ReadAs<Accounts>();
        Assert.Equal(1000, after.Balance);
        Assert.Empty(after.Market!.Recent);
        Assert.Equal(0, Assert.Single(after.Market.Merchants).Fen);
    }

    /// <summary>重复、过时、零键和未登记项目不能二次结算。</summary>
    /// <returns>只有登记的单价和原键出现在唯一回执中。</returns>
    [Fact]
    public async Task DuplicateAndUnknownAreNotCharges()
    {
        await using var app = Create();
        await app.StartAsync();
        var driver = app.Client("director");
        async Task<bool> Send(string issue, long operationKey)
        {
            var r = await driver.ExecuteAsync(new("stand.attempt"), new { issue, operationKey });
            Assert.Equal(CallStatus.Committed, r.Status);
            return r.Result.GetBoolean();
        }
        Assert.False(await Send("normal", 0));
        Assert.True(await Send("normal", 15));
        Assert.False(await Send("normal", 15));
        Assert.False(await Send("normal", 13));
        Assert.False(await Send("unknown", 16));
        var account = driver.Query(new("commerce.audit")).Result.ReadAs<Accounts>();
        Assert.Equal(686, account.Balance);
        var single = Assert.Single(account.Market!.Recent);
        Assert.Equal(15, single.OperationKey);
        Assert.Equal(TestStand.Rate, single.Price);
    }
}
