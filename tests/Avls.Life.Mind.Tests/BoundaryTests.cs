// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：验证主观隔离、旧轮重放、到期、歧义和实际结果的独立性。
// ============================================================================

using Avls.Framework;

namespace Avls.Life.Mind.Tests;

/// <summary>不依赖业务案例的单角色认知与执行约束。</summary>
public sealed class BoundaryTests
{
    /// <summary>角色没有诊断、记忆、感知投递、越级执行或排期权。</summary>
    /// <returns>实际装配与未授权检查。</returns>
    [Fact]
    public async Task GrantsAndProvenance()
    {
        await using var r = await Rig.Start();
        Assert.Equal(["lc.dm.intend", "lc.mind.observe"], r.Actor.Discover().Select(x => x.Name).Order().ToArray());
        Assert.Equal(CallStatus.Unauthorized, r.Actor.Query(new("probe.use_count")).Status);
        var direct = await r.Actor.ExecuteAsync(new("probe.apply"), new { operationKey = 1L, target = "origin" });
        var scheduled = await r.Actor.ScheduleAsync("lc.dm.intend", r.App.Now, new { turn = 1L, text = "碰一下" });
        var injected = await r.Driver.ExecuteAsync(new("lc.mind.notice"), new { item = Rig.Signal() });
        Assert.Equal(CallStatus.Rejected, direct.Status);
        Assert.Equal(CallStatus.Rejected, scheduled.Status);
        Assert.Equal(CallStatus.Rejected, injected.Status);
        Assert.Null(direct.WorkId);
        Assert.Null(scheduled.WorkId);
        Assert.Null(injected.WorkId);
        Assert.Equal(0, r.Count);
        Assert.False(await r.Send(Rig.Signal(topic: "foreign")));
        Assert.False(await r.Send(Rig.Signal(topic: "b", score: 61)));
        Assert.False(await r.Send(Rig.Signal(life: long.MaxValue)));
        Assert.False(await r.Send(Rig.Signal() with { Options = [new("other", "x", "绕过")] }));
        Assert.True(await r.Send(Rig.Signal()));
        Assert.False(await r.Send(Rig.Signal("旧包覆盖")));
        var o = await r.Open();
        Assert.DoesNotContain("旧包覆盖", o.Text);
        Assert.DoesNotContain("origin", o.Text);
        Assert.DoesNotContain("probe", o.Text);
        Assert.DoesNotContain("lc.", o.Text);
        Assert.Equal(o, await r.Open());
    }

    /// <summary>创建安排、真实尝试、反馈与重放分属不同阶段。</summary>
    /// <returns>等待真实执行和后续复核。</returns>
    [Fact]
    public async Task AdmissionIsNotAnEffect()
    {
        await using var r = await Rig.Start();
        Assert.True(await r.Send(Rig.Signal()));
        var o = await r.Open();
        Assert.Equal(CallStatus.Committed, await r.Say(o.Turn, "我想先碰一下。"));
        Assert.Equal("Admitted", r.Review.Stage);
        Assert.Equal(0, r.Seen.Turn);
        Assert.Equal(CallStatus.Committed, await r.Say(o.Turn, "我想先碰一下。"));
        Assert.Equal(CallStatus.Rejected, await r.Say(o.Turn, "先等等"));
        await r.At();
        await r.Reconcile();
        Assert.Equal("Completed", r.Review.Stage);
        Assert.True(r.Review.OperationKey > 0);
        Assert.Equal(1, r.Count);
        Assert.Contains("我做完了", (await r.Open()).Text);
        Assert.Equal(CallStatus.Committed, await r.Say(o.Turn, "我想先碰一下。"));
        Assert.Equal(1, r.Count);
    }

    /// <summary>只有当前注意内容变化或新的强刺激才会中断原轮。</summary>
    /// <returns>验证局部版本与撤回水位。</returns>
    [Fact]
    public async Task LocalSupersessionAndWithdrawal()
    {
        await using var r = await Rig.Start();
        Assert.True(await r.Send(Rig.Signal()));
        var original = await r.Open();
        Assert.True(await r.Send(Rig.Signal("有个很轻的声音", "b", actionable: false)));
        Assert.Equal(original, r.Seen);
        Assert.True(await r.Send(Rig.Signal("出现强刺激", "c", score: 90, actionable: false)));
        Assert.Equal(CallStatus.Rejected, await r.Say(original.Turn, "碰一下"));
        var next = await r.Open();
        Assert.Contains("出现强刺激", next.Text);
        Assert.Contains("我看到一件东西", next.Text);
        Assert.True(await r.Send(new("a", 2, "", 0, 0, [])));
        Assert.False(await r.Send(Rig.Signal()));
        Assert.Equal(CallStatus.Rejected, await r.Say(next.Turn, "碰一下"));
        Assert.DoesNotContain("碰一下", (await r.Open()).Text);
    }

    /// <summary>拒绝的外层投递连同记忆依据一起回滚，等于到期点即无效。</summary>
    /// <returns>精确到一个逻辑刻度的时效核验。</returns>
    [Fact]
    public async Task RollbackAndExpiry()
    {
        await using var r = await Rig.Start();
        var item = Rig.Signal(life: 20);
        Assert.Equal(CallStatus.Rejected, (await r.Driver.ExecuteAsync(new("probe.inject"), new { item, abort = true })).Status);
        Assert.Equal(0, (await r.Open()).Turn);
        Assert.True(await r.Send(item));
        var o = await r.Open();
        await r.At(19);
        Assert.Equal(o, r.Seen);
        await r.At(20);
        Assert.Equal(0, r.Seen.Turn);
        Assert.Equal(CallStatus.Rejected, await r.Say(o.Turn, "碰一下"));
        Assert.Equal(0, r.Count);
    }

    /// <summary>排队期间目标被替换时，即使短语和目标编号完全一样也须重新取得决定。</summary>
    /// <returns>确认重新分配资源后 claim 仍会复核来源版本。</returns>
    [Fact]
    public async Task ChangedAfterAdmissionBeforeClaim()
    {
        await using var r = await Rig.Start();
        await r.Driver.ExecuteAsync(new("probe.points"), new { amount = 0 });
        await r.Send(Rig.Signal());
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, "碰一下"));
        await r.At();
        Assert.Equal(0, r.Count);
        Assert.True(await r.Send(Rig.Signal("对象已换版", version: 2)));
        await r.Driver.ExecuteAsync(new("probe.points"), new { amount = 100 });
        await r.At();
        await r.Reconcile();
        Assert.Equal("Interrupted", r.Review.Stage);
        Assert.Equal(0, r.Count);
        var current = await r.Open();
        Assert.Contains("对象已换版", current.Text);
        Assert.Equal(CallStatus.Committed, await r.Say(current.Turn, "碰一下"));
        await r.At();
        Assert.Equal(1, r.Count);
    }

    /// <summary>相近句只产生问题。确认要求紧邻的下一有效轮、原有版本和未过期的短时机会。</summary>
    /// <param name="change">在候选与确认间替换的条件。</param>
    /// <param name="expected">预期真正发生的动作数。</param>
    /// <returns>核对表达、重新选择、超时、撤回及换版。</returns>
    [Theory]
    [InlineData("same", 1)]
    [InlineData("replaced", 0)]
    [InlineData("timeout", 0)]
    [InlineData("decline", 0)]
    [InlineData("unavailable", 0)]
    public async Task ClarificationIsNotAuthority(string change, int expected)
    {
        await using var r = await Rig.Start();
        await r.Send(Rig.Signal());
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, "先碰一碰这东西一下。"));
        Assert.Equal("Proposed", r.Review.Stage);
        Assert.Equal(0, r.Review.ActivityId);
        Assert.Equal(0, r.Count);
        Assert.Equal(0, r.App.PendingWorkCount);
        if (change == "replaced") await r.Send(Rig.Signal(version: 2));
        if (change == "unavailable") await r.Send(new("a", 2, "", 0, 0, []));
        if (change == "timeout") await r.At(TimeSpan.TicksPerMinute * 2);
        var question = await r.Open();
        if (change is "same" or "decline") Assert.Contains("确认这样做", question.Text);
        else Assert.DoesNotContain("确认这样做", question.Text);
        if (change == "decline")
        {
            Assert.Equal(CallStatus.Committed, await r.Say(question.Turn, "等等"));
            await r.At(TimeSpan.TicksPerMinute * 5);
            question = await r.Open();
        }
        Assert.Equal(CallStatus.Committed, await r.Say(question.Turn, "确认这样做"));
        await r.At(r.App.Now.Ticks);
        await r.Reconcile();
        Assert.Equal(expected, r.Count);
        Assert.Equal(expected == 0 ? "Unsupported" : "Completed", r.Review.Stage);
    }

    /// <summary>过去看见的对象即使被唤回，也没有当前机会。</summary>
    /// <returns>核对回忆文字和真实执行计数。</returns>
    [Fact]
    public async Task MemoryCannotAuthorize()
    {
        await using var r = await Rig.Start();
        await r.Send(Rig.Signal("之前的蓝色标记"));
        var o = await r.Open();
        await r.Send(Rig.Signal("现在看不见了", version: 2, actionable: false));
        Assert.Equal(CallStatus.Rejected, await r.Say(o.Turn, "碰一下"));
        var next = await r.Open();
        Assert.Contains("我记得", next.Text);
        Assert.Contains("蓝色标记", next.Text);
        Assert.DoesNotContain("碰一下", next.Text);
        Assert.Equal(CallStatus.Committed, await r.Say(next.Turn, "碰一下"));
        Assert.Equal("Unsupported", r.Review.Stage);
        Assert.Equal(0, r.Count);
    }

    /// <summary>主动回想能跨主题唤回旧经历，普通关注不读无关片段。过期后不能再唤回。</summary>
    /// <returns>使用真实逻辑时间区分记忆年龄与当前机会。</returns>
    [Fact]
    public async Task DeliberateRecallAndForgetting()
    {
        await using var r = await Rig.Start();
        await r.Send(Rig.Signal("旧时见过一枚叶片", score: 1, life: 3));
        var first = await r.Open();
        Assert.Equal(CallStatus.Committed, await r.Say(first.Turn, "先等等"));
        await r.At(3);
        await r.Send(Rig.Signal("另一种线索", "b", actionable: false, life: TimeSpan.TicksPerDay));
        var second = await r.Open();
        Assert.DoesNotContain("叶片", second.Text);
        Assert.Equal(CallStatus.Committed, await r.Say(second.Turn, "回想一下"));
        var recalled = await r.Open();
        Assert.Contains("叶片", recalled.Text);
        Assert.DoesNotContain("碰一下", recalled.Text);
        Assert.Equal(CallStatus.Committed, await r.Say(recalled.Turn, "等等"));
        await r.At(TimeSpan.TicksPerHour * 2);
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, "回想一下"));
        Assert.DoesNotContain("叶片", (await r.Open()).Text);
    }

    /// <summary>拒绝记录窗口以外的早期旧轮，反复投影时保持记忆和决定的容量约束。</summary>
    /// <returns>实际触发三十二次以上的记忆写入和十六次以上的重放淘汰。</returns>
    [Fact]
    public async Task BoundedReplayAndStrongDistraction()
    {
        await using var r = await Rig.Start();
        for (int i = 1; i <= 48; i++)
        {
            Assert.True(await r.Send(Rig.Signal(new string('字', 160), version: i)));
            var view = await r.Open();
            Assert.Equal(i, view.Turn);
            Assert.Equal(CallStatus.Committed, await r.Say(view.Turn, "先等等"));
        }
        Assert.Equal(CallStatus.Rejected, await r.Say(1, "先等等"));
        Assert.Equal(CallStatus.Committed, await r.Say(48, "先等等"));
        Assert.Equal(0, r.Count);
    }

    /// <summary>明确业务拒绝和原键无法核对分别收束，均不产生成功经历。</summary>
    /// <param name="code">提供者的测试业务码。</param>
    /// <param name="stage">受信调度侧应见阶段。</param>
    /// <returns>核对实际尝试次数。</returns>
    [Theory]
    [InlineData("No", "Declined")]
    [InlineData("Unknown", "Unconfirmed")]
    public async Task RejectionAndUnknown(string code, string stage)
    {
        await using var r = await Rig.Start(code);
        await r.Send(Rig.Signal());
        Assert.Equal(CallStatus.Committed, await r.Say((await r.Open()).Turn, "碰一下"));
        await r.At();
        await r.Reconcile();
        Assert.Equal(stage, r.Review.Stage);
        var o = await r.Open();
        Assert.DoesNotContain("我做完了", o.Text);
        if (code == "No") Assert.Contains("没能完成", o.Text);
        else Assert.Equal(0, o.Turn);
        Assert.Equal(1, r.Count);
    }
}
