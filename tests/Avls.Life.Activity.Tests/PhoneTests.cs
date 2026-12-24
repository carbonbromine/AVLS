// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：通过实际活动提交、独立审批和手机积分验证 P01–P05 与 F07 的获知边界。
// ============================================================================

using static Avls.Life.Activity.Tests.World;

namespace Avls.Life.Activity.Tests;

/// <summary>严格接入用例共用的动作。控制者只能安排阅读，不能直接写入已读事实。</summary>
internal static class MessagePlan
{
    internal static readonly FactSource Source = new("reader", ["ReplySeen", "ApprovalSeen"]);
    internal static StepSpec Read => Step("read_message", """{"messageId":"M1"}""", "read");
    internal static SubmitRequest Apply(long no, string fact = "ReplySeen") =>
        Create(no, "apply", Step("apply", id: "send")) with
        {
            Stop = new(StopKind.WaitFact, "reader", fact, "$send.sessionId", Nine.Ticks + 10 * TimeSpan.TicksPerMinute)
        };
    internal static Perception Visible(World w) => w.Read<Perception>("reader.visible");
}

/// <summary>后台审批、公开提示、实际获知分属三个不同的可复核时点。</summary>
public sealed class PhoneTests
{
    private static Task<World> Setup(bool approve = true) =>
        Start([Allow("apply", new Choice("apply")), Allow("read", new Choice("read_message", "M1"))],
            [Office.Apply, Phone.ReadAction], [new Office(approve), new MindStub(), new Phone(), new FeedbackProbe()],
            [MessagePlan.Source], feedback: new("observer", ["read_message"]));

    private static async Task Notify(World w, string fact = "ReplySeen", long minimum = 1)
    {
        Assert.True((await w.Since(MessagePlan.Apply(1, fact), minimum)).Accepted);
        await w.At(11, 59);
        Assert.Equal(0, MessagePlan.Visible(w).AlertAt);
        await w.At(12);
        Assert.Equal("WaitFact", w.Status(1).Reason);
        Assert.True(w.Status(1).Reminded);
    }

    /// <summary>P01、P03、F07 批准与拒绝的提示、时间及可选对象相同，读完才有不同正文和事实。</summary>
    /// <param name="fact">验证已读条件或已知批准条件。</param>
    /// <returns>比较两个世界相同输入下第四秒和第五秒的结果。</returns>
    [Theory]
    [InlineData("ReplySeen")]
    [InlineData("ApprovalSeen")]
    public async Task ApprovalDoesNotRevealContent(string fact)
    {
        await using var yes = await Setup();
        await using var no = await Setup(false);
        foreach (var w in new[] { yes, no })
        {
            await Notify(w, fact);
            Assert.Equal(w == yes, w.Read<Letter>("office.audit").Approved);
            Assert.Equal(new Perception("有新消息", "M1", Nine.Ticks + 12 * TimeSpan.TicksPerMinute), MessagePlan.Visible(w));
            await w.At(15);
            await w.Run("health.set", new { value = Full with { Points = 20 } });
            Assert.True((await w.Submit(Create(2, "read", MessagePlan.Read))).Accepted);
            await w.At(15, 4);
            Assert.Null(MessagePlan.Visible(w).Body);
        }
        Assert.Equal(MessagePlan.Visible(yes), MessagePlan.Visible(no));
        Assert.Equal(yes.Handoff(1), no.Handoff(1));
        Assert.Equal(yes.Read<FeedbackWindow>("observer.peek").Items, no.Read<FeedbackWindow>("observer.peek").Items);
        foreach (var w in new[] { yes, no })
        {
            await w.At(15, 5);
            var visible = MessagePlan.Visible(w);
            Assert.Equal(w == yes ? "批准" : "拒绝", visible.Body);
            Assert.Equal(w.App.Now.Ticks, visible.SeenAt);
            Assert.Equal(w == no && fact == "ApprovalSeen" ? "WaitFact" : "NeedDM", w.Status(1).Reason);
            Assert.Equal("Completed", w.Status(2).Reason);
            await w.At(16);
            Assert.Equal(1, MessagePlan.Visible(w).Deliveries);
            Assert.Equal(1, w.Read<Letter>("office.audit").Requests);
        }
    }

    /// <summary>改版前保持人物原有认知，读完新版拒绝后不能再凭旧批准建立新等待。</summary>
    /// <returns>验证新版已读与批准两项事实各自的生效条件。</returns>
    [Fact]
    public async Task F07_RereadingReplacesOnlyKnownContent()
    {
        await using var w = await Setup();
        await Notify(w, "ApprovalSeen");
        Assert.True((await w.Submit(Create(2, "read", MessagePlan.Read))).Accepted);
        await w.At(12, 5);
        Assert.Equal("NeedDM", w.Status(1).Reason);
        await w.Run("office.revise");
        Assert.Equal("批准", MessagePlan.Visible(w).Body);
        Assert.True((await w.Submit(Create(3, "read", MessagePlan.Read))).Accepted);
        await w.At(12, 10);
        Assert.True(MessagePlan.Visible(w) is { Body: "拒绝", Version: 2, Deliveries: 2 });
        var wait = MessagePlan.Apply(4) with { Stop = new(StopKind.WaitFact, "reader", "ReplySeen", "R17") };
        Assert.True((await w.Since(wait, 2)).Accepted);
        Assert.True((await w.Submit(wait with { RequestNo = 5, Stop = wait.Stop with { Fact = "ApprovalSeen" } })).Accepted);
        await w.At(13);
        Assert.Equal("NeedDM", w.Status(4).Reason);
        Assert.Equal("WaitFact", w.Status(5).Reason);
        Assert.Equal(1, w.Read<Letter>("office.audit").Requests);
    }

    /// <summary>P02 清醒但缺少最低投入、屏幕或手部时不能开立有效阅读。</summary>
    /// <param name="points">认知容量。</param>
    /// <param name="screen">屏幕是否可见。</param>
    /// <param name="hand">是否有一只手可用。</param>
    /// <returns>推进到超过阅读窗口，仍没有正文或参与记录。</returns>
    [Theory]
    [InlineData(19, true, true)]
    [InlineData(20, false, true)]
    [InlineData(20, true, false)]
    public async Task VisualConditions(int points, bool screen, bool hand)
    {
        await using var w = await Setup();
        await Notify(w);
        await w.Run("health.set", new { value = Full with { Points = points, Screen = screen, Left = hand, Right = false } });
        await w.Submit(Create(2, "read", MessagePlan.Read));
        await w.At(15);
        Assert.Equal("Resources", w.Status(2).Reason);
        Assert.Empty(w.Read<Reading[]>("phone.audit"));
        Assert.Empty(w.Read<FeedbackWindow>("observer.peek").Items);
        Assert.Null(MessagePlan.Visible(w).Body);
    }

    /// <summary>P04、P05 缺一秒屏幕或正文中途更新必须重新阅读，不借用另一会话的投入。</summary>
    /// <param name="cause">屏幕关闭、版本变化或本会话暂停。</param>
    /// <returns>核对失败窗口的累计时间和后续真实阅读的版本。</returns>
    [Theory]
    [InlineData("screen")]
    [InlineData("version")]
    [InlineData("other")]
    public async Task WindowIsBoundToSessionAndContent(string cause)
    {
        await using var w = await Setup();
        await Notify(w, minimum: cause == "version" ? 2 : 1);
        await w.Submit(Create(2, "read", MessagePlan.Read));
        await w.At(12, 2);
        if (cause == "screen") await w.Run("health.set", new { value = Full with { Screen = false } });
        if (cause == "version") await w.Run("office.revise");
        if (cause == "other")
        {
            Assert.True((await w.Command(3, 2, Control.Pause)).Accepted);
            Assert.True((await w.Submit(Create(4, "read", MessagePlan.Read))).Accepted);
        }
        await w.At(12, 3);
        if (cause == "screen") await w.Run("health.set", new { value = Full });
        await w.At(12, 5);
        Assert.Equal("SessionFailed", w.Status(2).ResultCode);
        Assert.Null(MessagePlan.Visible(w).Body);
        Assert.Equal("WaitFact", w.Status(1).Reason);
        long seconds = cause switch { "screen" => 4, "other" => 2, _ => 5 };
        Assert.Equal(seconds * TimeSpan.TicksPerSecond, w.Read<Reading[]>("phone.audit")[0].Ticks);
        if (cause != "other") Assert.True((await w.Submit(Create(3, "read", MessagePlan.Read))).Accepted);
        await w.At(13);
        Assert.Equal("NeedDM", w.Status(1).Reason);
        Assert.Equal(cause == "version" ? "拒绝" : "批准", MessagePlan.Visible(w).Body);
        Assert.Equal(1, MessagePlan.Visible(w).Deliveries);
        Assert.Equal(cause == "version" ? 2 : 1, MessagePlan.Visible(w).Version);
    }
}
