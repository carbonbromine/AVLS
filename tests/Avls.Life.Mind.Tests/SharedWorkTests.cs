// ============================================================================
// 模块分层：Tests - Avls.Life.Mind.Tests
// 文件职责：验证同刻岗位和跨岗预算、实际工资、轮转与交接的共同事务。
// ============================================================================

using Avls.Framework;
using Avls.Life.Commerce;
using Avls.Life.Mind;
using Avls.MindLab;
using static Avls.Life.Mind.Tests.CommunityRig;
using static Avls.Life.Mind.Tests.HabitatRig;
using static Avls.Life.Mind.Tests.RosterRig;

namespace Avls.Life.Mind.Tests;

/// <summary>所有人都经 Mind、DM 和 Activity 报名，验收端只观察实际支付与真实考勤。</summary>
public sealed class SharedWorkTests
{
    /// <summary>两份同号申请只有一份能结薪。顺位随配置改变，先提交和先安装均无特权。</summary>
    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 1)]
    [InlineData(false, false, 1)]
    public async Task LastPost(bool reverse, bool swap, int offset)
    {
        var seed = Seed(order: offset);
        if (swap) Array.Reverse(seed.People);
        await using var app = await OpenWorld(seed, reverse);
        var winner = new Rig(app, offset == 0 ? "a." : "b.");
        var other = new Rig(app, offset == 0 ? "b." : "a.");
        await Compete(app, Work, swap ? ["b", "a"] : ["a", "b"]);
        Assert.All(Firm(app).Applicants, x => Assert.Equal("Pending", x.Claim.Phase));
        Assert.Equal(Duty(winner).OperationKey, Duty(other).OperationKey);
        Assert.Equal(0, Firm(app).Reserved);
        await Pass(app, 1);
        Assert.Equal("OnDuty", Duty(winner).Result);
        Assert.Equal("Outbid", Duty(other).Result);
        Assert.Equal(1, Duty(other).Effective);
        Assert.Equal(1300, Firm(app).Reserved);
        Assert.Equal(5000, Firm(app).Cash);
        Assert.Empty(Money(winner).Recent);
        Assert.Empty(Money(other).Recent);
        Assert.Equal(0, Firm(app).Payroll[0].Units);
        await Pass(app, 4 * Minute - 2);
        Assert.Equal(400, Money(winner).Balance);
        await Pass(app, 1);
        Assert.Equal("Paid", Duty(winner).Result);
        Assert.Equal(4 * Minute, Duty(winner).Effective);
        Assert.Equal(1700, Money(winner).Balance);
        Assert.Equal(400, Money(other).Balance);
        Assert.Equal(3700, Firm(app).Cash);
        Assert.Equal(0, Firm(app).Reserved);
        Assert.Equal(1, Firm(app).Payroll[0].Units);
        Assert.Equal(0, Line(other).Units);
        Assert.Equal(5800, Money(winner).Balance + Money(other).Balance + Firm(app).Cash);
    }

    /// <summary>同一时间做完两项工作的两位居民均获原薪。不得因先看到另一人结账就被拒付。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinishTogether(bool reverse)
    {
        await using var app = await OpenWorld(Seed(jobs: [JobAt(limit: 2)], funding: 2600), reverse);
        await Compete(app, Work, "b", "a");
        await Pass(app, 3 * Minute);
        Assert.Equal(2600, Firm(app).Reserved);
        Assert.Equal(2600, Firm(app).Cash);
        await Pass(app, Minute);
        Assert.Equal(0, Firm(app).Cash);
        Assert.Equal(0, Firm(app).Reserved);
        Assert.Equal(2, Firm(app).Payroll[0].Units);
        Assert.Equal(1700, Money(new(app, "a.")).Balance);
        Assert.Equal(1700, Money(new(app, "b.")).Balance);
    }

    private static MindProfile Working => new MindProfile([new("living", "把手头的事做好", 95)],
        [new("living", "commerce", "desk", 95), new("living", "transit", "routes", 95)])
        { During = new(ReviewMinutes: 1) };

    /// <summary>中止立即归还。暂停仍保留到原截止，不会使第二人提前占用。两者均不转移工资。</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ReleasedWorkIsVisibleAgain(bool pause, bool reverse)
    {
        var seed = Seed(jobs: [JobAt(end: 590)], funding: 1300, people: [Person("a", profile: Working), Person("b")]);
        await using var app = await OpenWorld(seed, reverse);
        var a = new Rig(app, "a.");
        var b = new Rig(app, "b.");
        Assert.Equal("Running", await Choose(a, Work));
        await Control(a, pause ? ActionChoice.Pause : ActionChoice.Interrupt);
        if (pause)
        {
            Assert.Equal("Held", Firm(app).Applicants[0].Claim.Phase);
            Assert.Equal(1300, Firm(app).Reserved);
            var seen = await See(b, "名额已被接下");
            Assert.DoesNotContain(Work, b.Desk.Choices);
            Assert.Equal(CallStatus.Committed, await b.Say(seen.Turn, "先等等"));
            await b.At(Nine + 16 * Minute);
        }
        Assert.Equal("Released", Firm(app).Applicants[0].Claim.Phase);
        Assert.Equal(0, Firm(app).Reserved);
        Assert.Equal(1300, Firm(app).Cash);
        Assert.Equal(Minute, Duty(a).Effective);
        Assert.Equal(pause ? "Expired" : "Interrupted", Duty(a).Result);
        Assert.Empty(Money(a).Recent);
        await Complete(b, Work, 4 * Minute);
        Assert.Equal(0, Firm(app).Cash);
        Assert.Equal(1, Firm(app).Payroll[0].Units);
        Assert.Equal(1700, Money(b).Balance);
        Assert.Equal(400, Money(a).Balance);
    }

    /// <summary>本人旧观察中的机会会在别人赢得工单后失效，不能借旧窗口抢工。</summary>
    [Fact]
    public async Task StalePostingIsNotACapability()
    {
        await using var app = await OpenWorld(Seed());
        var a = new Rig(app, "a.");
        var b = new Rig(app, "b.");
        var old = await See(b, Work);
        Assert.Equal("Running", await Choose(a, Work));
        await Pass(app, 1);
        Assert.Equal(0, b.Seen.Turn);
        Assert.Equal(CallStatus.Rejected, await b.Say(old.Turn, Work));
        Assert.Null(Line(b).Last);
        Assert.Equal(1300, Firm(app).Reserved);
        Assert.Equal("None", Firm(app).Applicants[1].Claim.Phase);
    }

    /// <summary>多于两人的岗位轮转按实际数量分配。隔天恢复名额，已支出的工资不重置。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NextShift(bool reverse)
    {
        await using var app = await OpenWorld(Seed(jobs: [JobAt(limit: 2)], funding: 5200,
            people: [Person("c"), Person("b"), Person("a")]), reverse);
        await Compete(app, Work, "c", "a", "b");
        await Pass(app, 4 * Minute);
        Assert.Equal(["Taken", "Taken", "Denied"], Firm(app).Applicants.Select(p => p.Claim.Phase));
        Assert.Equal(2600, Firm(app).Cash);
        await Pass(app, 24 * Hour - 4 * Minute);
        Assert.Equal(2600, Firm(app).Cash);
        Assert.Equal(2, Firm(app).Payroll[0].Total);
    }

    /// <summary>第三人独自在另一岗取得名额，不会抵消本岗上一批争抢产生的顺位。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeparateJobLines(bool reverse)
    {
        var first = JobAt(end: 590);
        var second = new Job("fill", "填单", "书写", 0, 2, 4, 700, Shift: new("a", 540, 590));
        var seed = Seed(jobs: [first, second], people: [Person("c"), Person("b"), Person("a", profile: Working)]);
        await using var app = await OpenWorld(seed, reverse);
        await Compete(app, Work, "b", "a");
        var c = new Rig(app, "c.");
        Assert.Equal("Running", await Choose(c, "到岗做一份填单"));
        Assert.Equal(Nine, app.Now.Ticks);
        await Control(new Rig(app, "a."), ActionChoice.Interrupt);
        var firm = Firm(app);
        Assert.Equal(["Released", "Denied", "Held"], firm.Applicants.Select(p => p.Claim.Phase));
        Assert.Equal(["a", ""], firm.Payroll.Select(p => p.Last));
        Assert.Equal("", firm.Last);
        Assert.Equal(700, firm.Reserved);
        await Pass(app, 4 * Minute);
        await Compete(app, Work, "a", "b");
        await Pass(app, 4 * Minute);
        var end = Firm(app);
        Assert.Equal(["Denied", "Taken", "Taken"], end.Applicants.Select(p => p.Claim.Phase));
        Assert.Equal(["b", ""], end.Payroll.Select(p => p.Last));
        Assert.Equal(3000, end.Cash);
    }

    private static async Task<Observation> ProposeOriginal(Rig person, string phrase)
    {
        var view = await person.Open();
        Assert.Contains(phrase, person.Desk.Choices);
        // 逐字复述选项会直接受理。这里刻意使用自然表述，让 DM 走需要本人确认的路径。
        Assert.Equal(CallStatus.Committed, await person.Say(view.Turn, "我现在想" + phrase + "。"));
        var request = person.Request;
        int index = Array.FindIndex(request.Input.Options, p => p.Phrase == phrase);
        Assert.True(index >= 0);
        Assert.Equal(CallStatus.Committed, await person.Resolve(request, "now", index + 1));
        Assert.Equal("Proposed", person.Review.Stage);
        await person.At(person.App.Now.Ticks + 2 * Second);
        var check = await person.Open();
        Assert.True(check.Verifying);
        return check;
    }

    /// <summary>语义服务先提议再确认。接回本人尚未过时的原工单，并且只能结一次薪。</summary>
    /// <param name="expired">在本人真正确认之前越过原截止，验证过期时不能借核对恢复。</param>
    /// <param name="reverse">交换公共与个人插件安装次序。</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SemanticConfirmationRetainsOnlyTheOriginalWork(bool expired, bool reverse)
    {
        var town = Seed(people: [Person("a", profile: Working), Person("b")]);
        await using var app = await OpenWorld(town, reverse, semantic: true);
        var a = new Rig(app, "a.");
        var offer = await ProposeOriginal(a, Work);
        Assert.Equal(CallStatus.Committed, await a.Say(offer.Turn, "确认这样做。"));
        await Pass(app, 0);
        var job = Duty(a);
        await Control(a, ActionChoice.Pause);
        var verify = await ProposeOriginal(a, Work);
        Assert.Equal(job.OperationKey, Duty(a).OperationKey);
        Assert.Equal(Minute, Duty(a).Effective);
        Assert.Equal(1300, Firm(app).Reserved);
        if (expired)
        {
            await a.At(job.FinishBy);
            Assert.Equal(CallStatus.Rejected, await a.Say(verify.Turn, "确认这样做。"));
            Assert.Empty(Money(a).Recent);
            Assert.Equal(0, Firm(app).Reserved);
            Assert.Equal(5000, Firm(app).Cash);
            return;
        }

        Assert.Equal(CallStatus.Committed, await a.Say(verify.Turn, "确认这样做。"));
        Assert.Equal("Resumed", a.Review.Stage);
        Assert.Equal(job.OperationKey, a.Review.OperationKey);
        await Pass(app, 3 * Minute - 1);
        Assert.Empty(Money(a).Recent);
        await Pass(app, 1);
        Assert.Equal(job.OperationKey, Assert.Single(Money(a).Recent).OperationKey);
        Assert.Equal(job.Required, Duty(a).Effective);
        Assert.Equal(3700, Firm(app).Cash);
        Assert.Equal(1, Firm(app).Payroll[0].Units);
    }
}
