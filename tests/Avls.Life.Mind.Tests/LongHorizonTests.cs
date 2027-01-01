// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：用逻辑时间跨越短期容量、长期保持、目标变化和休眠，检查回忆与再次行动的边界。
// ============================================================================

using Avls.Framework;

namespace Avls.Life.Mind.Tests;

/// <summary>在没有网络和业务故事的情况下验证独立印证、记忆时效和未来打算。</summary>
public sealed class LongHorizonTests
{
    private const long Hour = TimeSpan.TicksPerHour;
    private const long Day = TimeSpan.TicksPerDay;

    /// <summary>生存期内对同一版本的重复注意不重建已经遗忘的低显著度经历。</summary>
    /// <returns>先等待原记忆过期，再换版检查旧内容是否被意外重新编码。</returns>
    [Fact]
    public async Task UnchangedCueDoesNotResurrectAnExpiredEpisode()
    {
        await using var r = await Rig.Start();
        await r.Send(Rig.Signal("蓝色微光", score: 1, actionable: false, life: Day));
        await Wait(r);
        await r.At(3 * Hour);
        Assert.Contains("蓝色微光", (await r.Open()).Text);
        await Wait(r);
        await r.Send(Rig.Signal("光已熄灭", version: 2, actionable: false));
        Assert.DoesNotContain("蓝色微光", (await r.Open()).Text);
    }

    /// <summary>三个月内连续接收新证据，强度饱和后仍按最近一次独立印证计算六十三日右端点。</summary>
    /// <returns>检查长时运行、窗口文字上限及反复回想不能延长寿命。</returns>
    [Fact]
    public async Task StrengthSaturatesAcrossMonths()
    {
        await using var r = await Rig.Start();
        for (int day = 0; day < 90; day++)
        {
            await r.At(day * Day);
            await r.Send(Rig.Signal("远方有钟声", version: day + 1, score: 92, actionable: false));
            var o = await r.Open();
            Assert.InRange(o.Text.Length, 1, 4096);
            await Wait(r);
        }
        await r.At((89 + 63) * Day - 1);
        await r.Send(Rig.Signal("寂静", version: 91, actionable: false));
        var last = await r.Open();
        Assert.Contains("远方有钟声", last.Text);
        await r.Say(last.Turn, "回想一下");
        await r.At((89 + 63) * Day);
        Assert.DoesNotContain("远方有钟声", (await r.Open()).Text);
    }

    /// <summary>四件挂心的事已满时第五条显式失败，早先的打算不会被静默替换。</summary>
    /// <returns>逐项放下后核实原有四条及容量恢复。</returns>
    [Fact]
    public async Task AimLimitDoesNotSilentlyOverwrite()
    {
        await using var r = await Rig.Start(semantic: true);
        for (int n = 0; n < 5; n++)
        {
            string topic = ((char)('a' + n)).ToString();
            await r.Send(Rig.Signal(topic: topic) with { Options = [new("use", "origin", $"考虑第{n}件事")] });
            if (n < 4) await Defer(r);
            else
            {
                await r.Classify("稍后再做", "later", 1);
                await r.Say((await r.Open()).Turn, "确认这样做");
                Assert.Equal("PlanLimit", r.Review.Stage);
                await r.Classify("等等", "wait", 0);
            }
            await r.Send(new(topic, 2, "", 0, 0, []));
        }
        await r.At(Hour);
        for (int n = 0; n < 4; n++)
        {
            var next = await r.Open();
            Assert.Contains($"想做的“考虑第{n}件事”", next.Text);
            await r.Say(next.Turn, "放下这件事");
            Assert.Equal("Released", r.Review.Stage);
        }
        var released = await r.Open();
        Assert.DoesNotContain("我还惦记着", released.Text);
        await r.Send(Rig.Signal(version: 3));
        // 新到的弱刺激不改变正在核对的释放反馈，要先消费这一轮，再由下一轮接纳新的打算。
        Assert.Equal(released, r.Seen);
        await r.Classify("等等", "wait", 0);
        await Defer(r);
        Assert.Equal(0, r.Count);
    }

    private static async Task Wait(Rig r)
    {
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, "先等等"));
        Assert.Equal("Wait", r.Review.Stage);
    }

    private static async Task Defer(Rig r)
    {
        await r.Classify("这件事我留到有空再做。", "later", 1);
        Assert.Equal("Proposed", r.Review.Stage);
        var question = await r.Open();
        Assert.Contains("留待以后再考虑", question.Text);
        Assert.Equal(CallStatus.Committed, await r.Say(question.Turn, "确认这样做"));
        Assert.Equal("Deferred", r.Review.Stage);
        Assert.Equal(0, r.Count);
        await r.Classify("先缓一会儿", "wait", 0);
    }

    /// <summary>显著事件被三十二条短期记录淘汰后仍可按来源唤回。后续观察有变化，旧印象不能重新授权。</summary>
    /// <returns>验证六日后的联想和十四日排他遗忘端点。</returns>
    [Fact]
    public async Task DistantMemoryIsNeitherCurrentNorImmortal()
    {
        await using var r = await Rig.Start();
        await r.Send(Rig.Signal("见过一道紫光", score: 95));
        await Wait(r);
        for (int i = 2; i <= 42; i++)
        {
            await r.Send(Rig.Signal($"短暂的光点{i}", version: i, actionable: false));
            await Wait(r);
        }
        await r.At(6 * Day);
        await r.Send(Rig.Signal("此处已经很暗", version: 43, actionable: false));
        var older = await r.Open();
        Assert.Contains("约6天前", older.Text);
        Assert.Contains("不同印象", older.Text);
        Assert.Contains("不能当作现状）：见过一道紫光", older.Text);
        Assert.DoesNotContain("短暂的光点", older.Text);
        Assert.DoesNotContain("碰一下", older.Text);
        Assert.Equal(CallStatus.Committed, await r.Say(older.Turn, "碰一下"));
        Assert.Equal("Unsupported", r.Review.Stage);
        Assert.Equal(0, r.Count);
        await r.At(14 * Day);
        await r.Send(Rig.Signal("又看到一束光", version: 44, actionable: false));
        Assert.DoesNotContain("紫光", (await r.Open()).Text);
    }

    /// <summary>同一版本多次开窗以及间隔过短的新版都不能强化。两次独立观察才巩固普通材料。</summary>
    /// <param name="newVersion">是否得到提供者的新证据。</param>
    /// <param name="interval">两次观察相隔的刻度。</param>
    /// <param name="retained">十五天后是否能唤回。</param>
    /// <returns>核对保持和延长后的遗忘端点。</returns>
    [Theory]
    [InlineData(false, 2 * Hour, false)]
    [InlineData(true, Hour - 1, false)]
    [InlineData(true, Hour, true)]
    public async Task SpacedIndependentEvidence(bool newVersion, long interval, bool retained)
    {
        await using var r = await Rig.Start();
        await r.Send(Rig.Signal("远处传来风铃", life: Day, actionable: false));
        await Wait(r);
        await r.At(interval);
        if (newVersion) await r.Send(Rig.Signal("远处传来风铃", version: 2, actionable: false));
        await Wait(r);
        await r.At(15 * Day);
        await r.Send(Rig.Signal("听见了脚步", version: 3, actionable: false));
        var view = await r.Open();
        Assert.Equal(retained, view.Text.Contains("风铃", StringComparison.Ordinal));
        Assert.Equal(retained, view.Text.Contains("相似经历", StringComparison.Ordinal));
        await Wait(r);
        await r.At(21 * Day + interval);
        await r.Send(Rig.Signal("听见了雷声", version: 4, actionable: false));
        Assert.DoesNotContain("风铃", (await r.Open()).Text);
    }

    /// <summary>普通注意不会读取无关的长期结果，主动回忆可以跨主题。失败只能形成失败经历。</summary>
    /// <param name="code">真实业务方返回的测试结果。</param>
    /// <param name="description">应被唤回的历史结果。</param>
    /// <returns>核对八日后的关联方向及无重复尝试。</returns>
    [Theory]
    [InlineData("OK", "我做完了")]
    [InlineData("No", "我没能完成")]
    public async Task ResultKeepsItsProvenance(string code, string description)
    {
        await using var r = await Rig.Start(result: code, semantic: true);
        await r.Send(Rig.Signal());
        await r.Classify("碰一下", "now", 1);
        await r.At();
        await r.Reconcile();
        await r.Classify("歇一下", "wait", 0);
        await r.At(8 * Day);
        await r.Send(Rig.Signal("不同的事", topic: "b", actionable: false));
        var unrelated = await r.Open();
        Assert.DoesNotContain(description, unrelated.Text);
        Assert.Equal(code == "No", unrelated.Text.Contains("我还惦记着", StringComparison.Ordinal));
        await r.Classify("努力想想从前", "recall", 0);
        var recall = await r.Open();
        Assert.Contains("约8天前", recall.Text);
        Assert.Contains(description, recall.Text);
        Assert.DoesNotContain("此刻我想得到的做法有", recall.Text);
        Assert.DoesNotContain("origin", recall.Text);
        Assert.Equal(1, r.Count);
        await r.Classify("歇一下", "wait", 0);
        await r.Send(Rig.Signal("再遇旧主题", version: 2, actionable: false));
        Assert.DoesNotContain(description, (await r.Open()).Text);
        await r.Classify("歇一下", "wait", 0);
        await r.At(8 * Day + 6 * Hour);
        await r.Send(Rig.Signal("再次注意到旧主题", version: 3, actionable: false));
        Assert.Contains(description, (await r.Open()).Text);
    }

    /// <summary>在结果到达后数日才重新观察，反馈仍可交付，但必须标明真正时间且不重复强化。</summary>
    /// <returns>验证首次读取时间晚于结果产生时间。</returns>
    [Fact]
    public async Task FeedbackAfterAbsenceIsDated()
    {
        await using var r = await Rig.Start();
        await r.Send(Rig.Signal());
        await r.Say((await r.Open()).Turn, "碰一下");
        await r.At();
        await r.Reconcile();
        await r.At(6 * Day);
        var notice = await r.Open();
        Assert.Contains("约6天前留下的反馈", notice.Text);
        Assert.DoesNotContain("刚才，我做完了", notice.Text);
        Assert.Equal(1, r.Count);
    }

    /// <summary>持续可见的原文经过数天仍标示最初送达时间，重复注意不会把它改成刚刚收到的内容。</summary>
    /// <returns>核对两个不同观察窗口的年龄与新版更新。</returns>
    [Fact]
    public async Task OldCuesStayDatedUntilReplaced()
    {
        await using var r = await Rig.Start();
        await r.Send(Rig.Signal("约定在明天", life: 7 * Day));
        await Wait(r);
        await r.At(4 * Day);
        Assert.Contains("约4天前传来的信息", (await r.Open()).Text);
        await Wait(r);
        await r.At(5 * Day);
        Assert.Contains("约5天前传来的信息", (await r.Open()).Text);
        await r.Send(Rig.Signal("约定已改期", version: 2));
        Assert.Contains("我现在注意到：约定已改期", (await r.Open()).Text);
    }

    /// <summary>延期必须明确同意，到期不自动行动。没有线索也能想起，失能不吞掉提醒，放下以后不再提示。</summary>
    /// <returns>在多个时刻验证开窗、拒绝确认和释放。</returns>
    [Fact]
    public async Task ReminderWakesButCannotResurrectAnAction()
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal(life: Hour / 4));
        await Defer(r);
        await r.At(Hour / 2 - 1);
        Assert.Equal(0, (await r.Open()).Turn);
        await r.Driver.ExecuteAsync(new("probe.span"), new { width = 0 });
        await r.At(Hour / 2);
        Assert.Equal(0, (await r.Open()).Turn);
        await r.Driver.ExecuteAsync(new("probe.span"), new { width = 1 });
        var reminder = await r.Open();
        Assert.Contains("我还惦记着", reminder.Text);
        Assert.Contains("现在能不能做还不清楚", reminder.Text);
        Assert.DoesNotContain("此刻我想得到的做法有", reminder.Text);
        Assert.Equal(reminder, await r.Open());
        Assert.Equal(CallStatus.Committed, await r.Say(reminder.Turn, "确认这样做"));
        Assert.Equal("Clarify", r.Review.Stage);
        Assert.Equal(0, r.Count);
        await r.Classify("先缓一会儿", "wait", 0);
        await r.At(Hour / 2 + 6 * Hour);
        var due = await r.Open();
        Assert.Contains("放下这件事", due.Text);
        Assert.Equal(CallStatus.Committed, await r.Say(due.Turn, "放下这件事"));
        Assert.Equal("Released", r.Review.Stage);
        await r.Classify("想一想", "recall", 0);
        Assert.DoesNotContain("我还惦记着", (await r.Open()).Text);
        await r.Classify("先缓一会儿", "wait", 0);
        await r.At(5 * Day);
        Assert.Equal(0, (await r.Open()).Turn);
        Assert.Equal(0, r.Count);
    }

    /// <summary>错过提醒窗口时应当继续提醒。真实完成同一件事才能消除它，同名的其他来源不能代替。</summary>
    /// <param name="same">第二次选择是否为同一个来源与主题。</param>
    /// <returns>验证重新决定、原尝试核对和后续的提醒状态。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompletionMustMatchAim(bool same)
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal());
        await Defer(r);
        await r.At(2 * Day);
        var missed = await r.Open();
        Assert.Contains("我还惦记着", missed.Text);
        await r.At(2 * Day + Hour);
        await r.Send(Rig.Signal(topic: same ? "a" : "b", version: 2));
        var view = await r.Open();
        Assert.NotEqual(missed.Turn, view.Turn);
        Assert.Contains("我还惦记着", view.Text);
        Assert.Equal(same, view.Text.Contains("现在可以重新考虑", StringComparison.Ordinal));
        Assert.Equal(0, r.Count);
        await r.Classify("碰一下", "now", 1);
        await r.At(r.App.Now.Ticks);
        await r.Reconcile();
        Assert.Equal("Completed", r.Review.Stage);
        await r.Classify("回想一下", "recall", 0);
        Assert.Equal(!same, (await r.Open()).Text.Contains("我还惦记着", StringComparison.Ordinal));
        Assert.Equal(1, r.Count);
    }

    /// <summary>延期记录在十四日端点被遗忘，未确认的建议从未形成记录。</summary>
    /// <param name="confirmed">是否在第二轮明确采纳延期。</param>
    /// <returns>不依赖后台计时器或世界新刺激。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExpiredOrUnconfirmedHasNoReminder(bool confirmed)
    {
        await using var r = await Rig.Start(semantic: true);
        await r.Send(Rig.Signal());
        if (confirmed) await Defer(r);
        else
        {
            await r.Classify("有空再弄吧", "later", 1);
            await r.Classify("还是等等", "wait", 0);
            await r.At(2 * Day);
            Assert.Equal(0, (await r.Open()).Turn);
        }
        await r.At(14 * Day);
        Assert.Equal(0, (await r.Open()).Turn);
        Assert.Equal(0, r.Count);
    }
}
