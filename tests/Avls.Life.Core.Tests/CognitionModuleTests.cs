// ============================================================================
// 模块分层：A3 - 脚本化认知协调与 K3 租约验收 (Avls.Life.Core.Tests)
// 文件职责：端到端验证 A01–A03、A16–A17、T02、T05–T06、T08、T10–T11、T14
//           以及主观封帧隔离、多原因合并、单飞去重与有界重规划。
// ============================================================================

using System.Text.Json;
using Avls.Kernel.Common;
using Avls.Kernel.Execution;
using Avls.Kernel.Hosting;
using Avls.Kernel.Operations;
using Avls.Life.Core.Activities;
using Avls.Life.Core.Attention;
using Avls.Life.Core.Cognition;
using Avls.Life.Core.Common;
using Avls.Life.Core.Intentions;
using Avls.Life.Core.Perception;
using static Avls.Life.Core.Cognition.CognitionCommands;

namespace Avls.Life.Core.Tests;

/// <summary>通过宿主装配与真实 K3 执行组验收 A3 脚本化认知边界。</summary>
public sealed class CognitionModuleTests
{
    private static readonly NamespaceId Life = new("life");
    private static readonly NamespaceId Body = new("body");
    private static readonly NamespaceId Mail = new("mail");
    private static readonly NamespaceId MailboxDomain = new("mailbox_domain");
    private static readonly ResourceId Speaker = new(Life, "devices", "speaker");
    private static readonly DateTimeOffset Origin = DateTimeOffset.UnixEpoch;
    private static readonly ContextId Shift = new("work_shift");
    private static readonly ActivityId Code = new("code");
    private static readonly ActivityId Drama = new("drama");
    private static readonly ActivityId Music = new("music");
    private static readonly ActivityId Phone = new("browse_phone");
    private static readonly ActivityId Reply = new("short_reply");
    private static readonly ActivityId Chat = new("long_chat");
    private static readonly ActivityId Rest = new("rest");
    private static readonly ActivityId Book = new("paused_book");

    /// <summary>构造期强制共享同一生命协调命名空间，并校验预算范围。</summary>
    [Fact]
    public void Constructor_EnforcesSharedCoordinatorAuthorityAndValidOptions()
    {
        var act = CreateActivities();
        var badPer = new PerceptionModule(new NamespaceId("other_obs"), [new(Mail, [StimulusKind.Notification])]);
        var okPer = CreatePerception();
        var badAtt = new AttentionModule(new NamespaceId("other_att"), okPer, act);

        Assert.Throws<ArgumentException>(() => new CognitionModule(act, badPer, new AttentionModule(Life, okPer, act)));
        Assert.Throws<ArgumentException>(() => new CognitionModule(act, okPer, badAtt));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CognitionOptions(maxPendingRequests: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CognitionOptions(maxTriggersPerRequest: 17));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CognitionOptions(historyCapacity: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CognitionOptions(maxReplansPerSession: -1));
    }

    /// <summary>A01 / A02 / A03：看剧→临时工作（可恢复或放弃）、短回复条件 AutoResume 不重造任务、长聊天保持前景。</summary>
    [Fact]
    public async Task DramaInterruptions_CoverResumeOrAbandon_ShortReplyAutoResume_AndLongChat()
    {
        var (act, per, att, cog, facts, runtime) = CreateRig();
        await using var _ = runtime;
        var life = runtime.Bind(Life);
        var mail = runtime.Bind(Mail);
        using var host = new ScriptedCognitionHost(runtime, life, cog);

        await Ok(life, LifeActivityCommands.Initialize(Id(), "home"));
        await Ok(life, LifeActivityCommands.Start(Id(), Drama, "drama", ExecutionMode.Foreground));
        var dramaOp = Find(act.Read(runtime.GetSnapshot()), Drama).Operation;
        await runtime.AdvanceToAsync(Min(10));

        // A02：短回复 -> 原子转交 -> 完成后条件 AutoResume 恢复原 drama OperationId
        await Ok(mail, PerceptionCommands.Report(Id(), StimulusKind.Notification, "ping-1", 1, StimulusIntensity.High, "chat"));
        var ping1 = PerceptionCommands.SignalId(Mail, StimulusKind.Notification, "ping-1");
        var r1 = Id();
        await host.EnqueueAsync(Id(), r1, "s-reply", [CognitionTrigger.FromStimulus(ping1, 1, StimulusIntensity.High)]);
        using (var turn = await host.TryClaimNextAsync())
        {
            Assert.NotNull(turn);
            var replyTrigger = new IntentionId("reply-done");
            var decision = new CognitionDecision(
                new IntentionId("int-reply"), CognitionActionKind.SwitchActivity, "reply_message",
                TargetActivity: Reply, TargetDefinition: "reply", TargetMode: ExecutionMode.Foreground,
                Displacement: ActivityDisplacement.Suspend, Recovery: ResumePolicy.AutoResume,
                RecoveryTrigger: replyTrigger, RecoveryValidUntil: Min(30));
            var receipt = await turn!.CompleteAsync(decision);
            Assert.Equal(ExecutionStatus.Succeeded, receipt.Status);
        }

        Assert.Equal(Reply, act.Read(runtime.GetSnapshot()).Foreground);
        await runtime.AdvanceToAsync(Min(12));
        await Ok(life, LifeActivityCommands.Complete(Id(), Reply));
        var revAfterReply = runtime.GetSnapshot().Revision;
        await Ok(life, LifeActivityCommands.Resume(Id(), Drama, ExecutionMode.Foreground,
            automatic: true, trigger: new IntentionId("reply-done"), revision: revAfterReply));
        Assert.Equal(Drama, act.Read(runtime.GetSnapshot()).Foreground);
        Assert.Equal(dramaOp, Find(act.Read(runtime.GetSnapshot()), Drama).Operation);
        Assert.Equal(1, act.Read(runtime.GetSnapshot()).Activities.Count(x => x.Activity.Id == Drama));

        // A03：长聊天 -> 认知回合结束，长聊天持续占前景，不自动恢复看剧；看剧保留在可恢复集合
        await Ok(mail, PerceptionCommands.Report(Id(), StimulusKind.Notification, "chat-2", 2, StimulusIntensity.High, "chat"));
        var chat2 = PerceptionCommands.SignalId(Mail, StimulusKind.Notification, "chat-2");
        await host.EnqueueAsync(Id(), Id(), "s-chat", [CognitionTrigger.FromStimulus(chat2, 2, StimulusIntensity.High)]);
        using (var turn = await host.TryClaimNextAsync())
        {
            var receipt = await turn!.CompleteAsync(new CognitionDecision(
                new IntentionId("int-chat"), CognitionActionKind.SwitchActivity, "start_long_chat",
                TargetActivity: Chat, TargetDefinition: "chat", TargetMode: ExecutionMode.Foreground,
                Displacement: ActivityDisplacement.Suspend, Recovery: ResumePolicy.PreferResume));
            Assert.Equal(ExecutionStatus.Succeeded, receipt.Status);
        }
        var chatView = act.Read(runtime.GetSnapshot());
        Assert.Equal(Chat, chatView.Foreground);
        Assert.Equal(ExecutionMode.Paused, Find(chatView, Drama).Activity.Mode);
        Assert.Equal(Drama, Assert.Single(chatView.Recoveries).Activity);
        Assert.Null(cog.Read(runtime.GetSnapshot()).ActiveTurn);

        // A01 放弃分支：长聊天结束后通过认知显式放弃看剧
        await Ok(life, LifeActivityCommands.Complete(Id(), Chat));
        await Ok(mail, PerceptionCommands.Report(Id(), StimulusKind.Notification, "work-3", 3, StimulusIntensity.High, "chat"));
        var work3 = PerceptionCommands.SignalId(Mail, StimulusKind.Notification, "work-3");
        await host.EnqueueAsync(Id(), Id(), "s-abandon", [CognitionTrigger.FromStimulus(work3, 3, StimulusIntensity.High)]);
        using (var turn = await host.TryClaimNextAsync())
        {
            var receipt = await turn!.CompleteAsync(new CognitionDecision(
                new IntentionId("int-abandon"), CognitionActionKind.AbandonActivity, "drop_drama",
                TargetActivity: Drama, Reason: "no_longer_interested"));
            Assert.Equal(ExecutionStatus.Succeeded, receipt.Status);
        }
        var finalView = act.Read(runtime.GetSnapshot());
        Assert.Equal(ActivityLifecycle.Abandoned, Find(finalView, Drama).Activity.Lifecycle);
        Assert.Empty(finalView.Recoveries);
    }

    /// <summary>T05 + T06：认知→刷手机原子前景转交（零瞬时恢复 Code、零双前景）；正常恢复与下班禁止恢复。</summary>
    [Fact]
    public async Task CognitionToPhoneHandoff_IsAtomicWithZeroTransientResume_AndRespectsOffShift()
    {
        var (act, per, att, cog, facts, runtime) = CreateRig();
        await using var _ = runtime;
        var life = runtime.Bind(Life);
        using var host = new ScriptedCognitionHost(runtime, life, cog);

        await Ok(life, LifeActivityCommands.Initialize(Id(), "office"));
        await Ok(life, LifeActivityCommands.OpenContext(Id(), Shift, "work-shift", due: Min(100), place: "office"));
        await Ok(life, LifeActivityCommands.Start(Id(), Music, "player", ExecutionMode.Background));
        await Ok(life, LifeActivityCommands.Start(Id(), Code, "coding", ExecutionMode.Foreground, Shift));
        var codeOp = Find(act.Read(runtime.GetSnapshot()), Code).Operation;

        await runtime.AdvanceToAsync(Min(20));
        var progressBefore = runtime.GetSnapshot().FindOperation(codeOp)!.Progress!.Amount;

        // 内部动机入队：不创建观察、不暂停工作、不占认知资源
        var breakId = new MotivationId("mind:desire_for_break");
        await Ok(life, AttentionCommands.UpsertMotivation(Id(), breakId, "mind", "desire_for_break", 1, StimulusIntensity.High));
        var reqId = Id();
        var (enqCmd, adm) = await host.EnqueueAsync(Id(), reqId, "s-break",
            [CognitionTrigger.FromMotivation(breakId, 1, StimulusIntensity.High, "fatigue")]);
        Assert.Equal(RuntimeCommandStatus.Success, enqCmd.Status);
        Assert.Equal(ExecutionAdmission.Enqueued, adm!.Value.Admission);
        Assert.Equal(Code, act.Read(runtime.GetSnapshot()).Foreground);
        Assert.Empty(per.ReadHistory(runtime.GetSnapshot()));

        // 同版本重复入队被去重拒绝
        var (dupEnq, _) = await host.EnqueueAsync(Id(), Id(), "s-break-dup",
            [CognitionTrigger.FromMotivation(breakId, 1, StimulusIntensity.High, "dup")]);
        Assert.Equal(RuntimeCommandStatus.Rejected, dupEnq.Status);

        // 领取：暂停 Code 并由临时认知 Operation 独占 ForegroundResource
        using var turn = await host.TryClaimNextAsync();
        Assert.NotNull(turn);
        var claimedSnap = runtime.GetSnapshot();
        var cogOp = cog.Read(claimedSnap).ActiveTurn!.OperationId!.Value;
        Assert.Equal(cogOp, Assert.Single(claimedSnap.GetResourceAllocations(act.ForegroundResource)).Operation);
        Assert.Equal(ExecutionMode.Paused, Find(act.Read(claimedSnap), Code).Activity.Mode);
        Assert.Single(turn!.Frame.TriggerMotivations);

        // 原子转交：Cognition -> BrowsePhone，在单次版本号递增内完成，期间零 activity.resumed(code) 事实
        facts.Clear();
        var revBeforeHandoff = claimedSnap.Revision;
        var phoneTrigger = new IntentionId("phone-break");
        var receipt = await turn.CompleteAsync(new CognitionDecision(
            new IntentionId("int-phone"), CognitionActionKind.SwitchActivity, "browse_phone",
            TargetActivity: Phone, TargetDefinition: "phone", TargetMode: ExecutionMode.Foreground,
            Displacement: ActivityDisplacement.Suspend, Recovery: ResumePolicy.AutoResume,
            RecoveryTrigger: phoneTrigger, RecoveryValidUntil: Min(90)));
        Assert.Equal(ExecutionStatus.Succeeded, receipt.Status);

        var handoffSnap = runtime.GetSnapshot();
        Assert.Equal(revBeforeHandoff + 1, handoffSnap.Revision);
        Assert.Equal(Phone, act.Read(handoffSnap).Foreground);
        Assert.Equal(Find(act.Read(handoffSnap), Phone).Operation,
            Assert.Single(handoffSnap.GetResourceAllocations(act.ForegroundResource)).Operation);
        Assert.Equal(OperationStatus.Completed, handoffSnap.FindOperation(cogOp)!.Status);
        Assert.Equal(ExecutionMode.Paused, Find(act.Read(handoffSnap), Code).Activity.Mode);
        Assert.DoesNotContain(facts, f => f.Topic == "life.activity.resumed");

        // 刷手机 10 分钟：在岗继续、音乐继续、暂停的 Code 产出增量为 0
        await runtime.AdvanceToAsync(Min(30));
        var midSnap = runtime.GetSnapshot();
        Assert.Equal(progressBefore, midSnap.FindOperation(codeOp)!.Progress!.Amount);
        Assert.Equal(TimeSpan.FromMinutes(30), midSnap.FindOperation(Find(act.Read(midSnap), Music).Operation)!.ActiveDuration);

        // 手机完成 -> 条件 AutoResume 恢复原 Code ID
        await Ok(life, LifeActivityCommands.Complete(Id(), Phone));
        await Ok(life, LifeActivityCommands.Resume(Id(), Code, ExecutionMode.Foreground,
            automatic: true, trigger: phoneTrigger, revision: runtime.GetSnapshot().Revision));
        Assert.Equal(Code, act.Read(runtime.GetSnapshot()).Foreground);
        Assert.Equal(codeOp, Find(act.Read(runtime.GetSnapshot()), Code).Operation);

        // T06：若再次刷手机期间已下班（WorkShift 到期），不得自动恢复
        var phone2 = new ActivityId("phone_late");
        var trig2 = new IntentionId("late-break");
        await Ok(life, LifeActivityCommands.Switch(Id(), phone2, "phone", ExecutionMode.Foreground,
            previous: Code, displacement: ActivityDisplacement.Suspend, trigger: trig2,
            recovery: ResumePolicy.AutoResume, validUntil: Min(120)));
        await runtime.AdvanceToAsync(Min(100)); // WorkShift 到期
        await Ok(life, LifeActivityCommands.Complete(Id(), phone2));
        var resLate = await life.ExecuteAsync(LifeActivityCommands.Resume(Id(), Code, ExecutionMode.Foreground,
            automatic: true, trigger: trig2, revision: runtime.GetSnapshot().Revision));
        Assert.Equal(RuntimeCommandStatus.Rejected, resLate.Status);
    }

    /// <summary>A16：认知等待期间世界继续推进且消息撤回；迟到回复动作被拒、认知资源原子释放、业务未读不变、重规划有界。</summary>
    [Fact]
    public async Task MessageWithdrawnDuringLatency_RejectsStaleAction_ReleasesResources_AndBoundsReplan()
    {
        var opts = new CognitionOptions(maxReplansPerSession: 1);
        var (act, per, att, cog, facts, runtime) = CreateRig(opts);
        await using var _ = runtime;
        var life = runtime.Bind(Life);
        var mail = runtime.Bind(Mail);
        var mailbox = runtime.Bind(MailboxDomain);
        using var host = new ScriptedCognitionHost(runtime, life, cog);

        await Ok(life, LifeActivityCommands.Initialize(Id(), "office"));
        await Ok(life, LifeActivityCommands.Start(Id(), Music, "player", ExecutionMode.Background));
        await Ok(life, LifeActivityCommands.Start(Id(), Code, "coding", ExecutionMode.Foreground));
        await Ok(mailbox, new RuntimeCommand(Id(), "mail.set", payload: JsonSerializer.SerializeToElement(new { unread = true })));

        // 同时存在一条未纳入请求的刺激，用于验证主观封帧不泄漏未注意内容
        await Ok(mail, PerceptionCommands.Report(Id(), StimulusKind.Notification, "hidden-msg", 1, StimulusIntensity.Low, "chat"));
        await Ok(mail, PerceptionCommands.Report(Id(), StimulusKind.Notification, "msg-1", 2, StimulusIntensity.High, "chat", "hello"));
        var msgId = PerceptionCommands.SignalId(Mail, StimulusKind.Notification, "msg-1");

        var req1 = Id();
        await host.EnqueueAsync(Id(), req1, "s-mail", [CognitionTrigger.FromStimulus(msgId, 2, StimulusIntensity.High)]);
        using var turn = await host.TryClaimNextAsync();
        Assert.NotNull(turn);
        Assert.Equal(msgId, Assert.Single(turn!.Frame.DeliveredObservations).Stimulus);
        Assert.DoesNotContain(turn.Frame.DeliveredObservations, o => o.Stimulus.Value.Contains("hidden-msg"));

        // 10:00:12 异步等待中：世界时钟照常推进，音乐继续播放，消息被撤回
        await runtime.AdvanceToAsync(Sec(12));
        await Ok(mail, PerceptionCommands.Withdraw(Id(), StimulusKind.Notification, "msg-1", 3));
        await runtime.AdvanceToAsync(Sec(20));
        var musicOp = Find(act.Read(runtime.GetSnapshot()), Music).Operation;
        Assert.Equal(TimeSpan.FromSeconds(20), runtime.GetSnapshot().FindOperation(musicOp)!.ActiveDuration);

        // 迟到回复决策返回 -> 拒绝执行 Reply，但原子释放认知前景资源
        var receipt = await turn.CompleteAsync(new CognitionDecision(
            new IntentionId("int-stale"), CognitionActionKind.SwitchActivity, "reply_stale",
            TargetActivity: Reply, TargetDefinition: "reply", TargetMode: ExecutionMode.Foreground));
        Assert.Equal(ExecutionStatus.Succeeded, receipt.Status);

        var after = runtime.GetSnapshot();
        Assert.DoesNotContain(act.Read(after).Activities, a => a.Activity.Id == Reply);
        Assert.Empty(after.GetResourceAllocations(act.ForegroundResource));
        var view = cog.Read(after);
        Assert.Null(view.ActiveTurn);
        Assert.Equal(1, view.TotalRejectedActions);
        var hist = Assert.Single(view.History);
        Assert.Equal(CognitionRequestStatus.ActionRejected, hist.Status);
        Assert.Equal("stimulus_no_longer_active", hist.OutcomeCode);
        Assert.False(Assert.Single(per.ReadHistory(after)).Acknowledged);
        Assert.True(after.TryReadState(MailboxDomain, "msg", out var mState));
        Assert.True(mState!.Value.GetProperty("unread").GetBoolean());

        // 有界重规划：第 1 次 replan 允许，超过 MaxReplansPerSession=1 后拒绝
        await Ok(mail, PerceptionCommands.Report(Id(), StimulusKind.Notification, "msg-2", 4, StimulusIntensity.High, "chat"));
        var msg2 = PerceptionCommands.SignalId(Mail, StimulusKind.Notification, "msg-2");
        var req2 = Id();
        var (rp1, _) = await host.EnqueueAsync(Id(), req2, "s-mail",
            [CognitionTrigger.FromStimulus(msg2, 4, StimulusIntensity.High)], replanOf: req1);
        Assert.Equal(RuntimeCommandStatus.Success, rp1.Status);
        using (var t2 = await host.TryClaimNextAsync())
        {
            await Ok(mail, PerceptionCommands.Withdraw(Id(), StimulusKind.Notification, "msg-2", 5));
            await t2!.CompleteAsync(new CognitionDecision(new IntentionId("int-rp1"), CognitionActionKind.NoOp, "noop"));
        }
        var (rp2, _) = await host.EnqueueAsync(Id(), Id(), "s-mail",
            [CognitionTrigger.FromStimulus(msg2, 4, StimulusIntensity.High)], replanOf: req2);
        Assert.Equal(RuntimeCommandStatus.Rejected, rp2.Status);
    }

    /// <summary>A17：认知执行器抛异常与 K3 租约超时均释放资源和物理槽、不伪造已读/确认、不统一恢复暂停任务。</summary>
    [Fact]
    public async Task CognitionFaultAndTimeout_ReleaseLeaseAndResources_WithoutFakeAckOrBlanketResume()
    {
        var clock = new ManualTimeProvider();
        var (act, per, att, cog, facts, runtime) = CreateRig();
        await using var _ = runtime;
        var life = runtime.Bind(Life);
        var mail = runtime.Bind(Mail);
        using var host = new ScriptedCognitionHost(runtime, life, cog,
            new RuntimeExecutionOptions(parallelism: 1, leaseTimeout: TimeSpan.FromSeconds(5)), clock);

        await Ok(life, LifeActivityCommands.Initialize(Id(), "office"));
        await Ok(life, LifeActivityCommands.Start(Id(), Book, "drama", ExecutionMode.Foreground));
        await Ok(life, LifeActivityCommands.Switch(Id(), Code, "coding", ExecutionMode.Foreground,
            previous: Book, displacement: ActivityDisplacement.Suspend, recovery: ResumePolicy.PreferResume));

        // 分支 1：脚本执行器抛异常
        await Ok(mail, PerceptionCommands.Report(Id(), StimulusKind.Notification, "err-1", 1, StimulusIntensity.High, "chat"));
        var err1 = PerceptionCommands.SignalId(Mail, StimulusKind.Notification, "err-1");
        await host.EnqueueAsync(Id(), Id(), "s-err", [CognitionTrigger.FromStimulus(err1, 1, StimulusIntensity.High)]);
        using (var turn = await host.TryClaimNextAsync())
        {
            var receipt = await turn!.ExecuteAndCompleteAsync((_, _) =>
                ValueTask.FromException<CognitionDecision>(new InvalidOperationException("model_down")));
            Assert.Equal(ExecutionStatus.Failed, receipt.Status);
            Assert.False(receipt.RetainsSlot);
        }

        var afterErr = runtime.GetSnapshot();
        Assert.Empty(afterErr.GetResourceAllocations(act.ForegroundResource));
        Assert.Null(cog.Read(afterErr).ActiveTurn);
        Assert.Equal(CognitionRequestStatus.Aborted, Assert.Single(cog.Read(afterErr).History).Status);
        Assert.False(Assert.Single(per.ReadHistory(afterErr)).Acknowledged);
        // 绝不无条件恢复 Code 或无关历史暂停的 Book
        Assert.Equal(ExecutionMode.Paused, Find(act.Read(afterErr), Code).Activity.Mode);
        Assert.Equal(ExecutionMode.Paused, Find(act.Read(afterErr), Book).Activity.Mode);

        // 分支 2：K3 租约超时
        await Ok(mail, PerceptionCommands.Report(Id(), StimulusKind.Notification, "tmo-1", 2, StimulusIntensity.High, "chat"));
        var tmo1 = PerceptionCommands.SignalId(Mail, StimulusKind.Notification, "tmo-1");
        await host.EnqueueAsync(Id(), Id(), "s-tmo", [CognitionTrigger.FromStimulus(tmo1, 2, StimulusIntensity.High)]);
        using (var turn = await host.TryClaimNextAsync())
        {
            clock.Advance(TimeSpan.FromSeconds(10)); // 超过 5 秒 LeaseTimeout
            var receipt = await turn!.CompleteAsync(new CognitionDecision(
                new IntentionId("int-late-tmo"), CognitionActionKind.SwitchActivity, "reply_late",
                TargetActivity: Reply, TargetDefinition: "reply", TargetMode: ExecutionMode.Foreground));
            Assert.Equal(ExecutionStatus.Expired, receipt.Status);
            Assert.False(receipt.RetainsSlot);
        }
        var afterTmo = runtime.GetSnapshot();
        Assert.Empty(afterTmo.GetResourceAllocations(act.ForegroundResource));
        Assert.DoesNotContain(act.Read(afterTmo).Activities, a => a.Activity.Id == Reply);
        Assert.Equal(2, cog.Read(afterTmo).TotalAborted);
    }

    /// <summary>T08 + T10：剧烈腹痛仍可自主决定继续工作、暂休或请假；请假结算在岗 Context 但保留独立工作目标。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SeverePain_SupportsContinueRestAndLeave_WhilePreservingWorkGoal(bool keepCodePausedOnLeave)
    {
        var (act, per, att, cog, facts, runtime) = CreateRig();
        await using var _ = runtime;
        var life = runtime.Bind(Life);
        var body = runtime.Bind(Body);
        using var host = new ScriptedCognitionHost(runtime, life, cog);

        await Ok(life, LifeActivityCommands.Initialize(Id(), "office"));
        await Ok(life, LifeActivityCommands.OpenContext(Id(), Shift, "work-shift", due: Min(480), place: "office"));
        await Ok(life, LifeActivityCommands.Start(Id(), Music, "player", ExecutionMode.Background));
        await Ok(life, LifeActivityCommands.Start(Id(), Code, "coding", ExecutionMode.Foreground, Shift));
        await Ok(life, UpsertGoal(Id(), "ship-m1", "完成 M1 里程碑", Code, "started"));
        var codeOp = Find(act.Read(runtime.GetSnapshot()), Code).Operation;

        await runtime.AdvanceToAsync(Min(15));
        var painId = PerceptionCommands.SignalId(Body, StimulusKind.Persistent, "abdominal_pain");
        await Ok(body, PerceptionCommands.Report(Id(), StimulusKind.Persistent, "abdominal_pain", 1,
            StimulusIntensity.Severe, "interoceptive", "sharp"));
        // Severe 疼痛刺激本身绝不自动 Cancel 工作
        Assert.Equal(Code, act.Read(runtime.GetSnapshot()).Foreground);

        // 决策 1：自主坚持继续工作（T08 + T04 抑制未变化版本）
        await host.EnqueueAsync(Id(), Id(), "s-pain-1", [CognitionTrigger.FromStimulus(painId, 1, StimulusIntensity.Severe)]);
        using (var t1 = await host.TryClaimNextAsync())
        {
            await t1!.CompleteAsync(new CognitionDecision(
                new IntentionId("int-cont"), CognitionActionKind.ContinuePrevious, "keep_coding",
                RecordDismissFeedback: true, HabituationDelta: 0.15m, CooldownTicks: TimeSpan.FromMinutes(5).Ticks));
        }
        Assert.Equal(Code, act.Read(runtime.GetSnapshot()).Foreground);
        Assert.Equal(codeOp, Find(act.Read(runtime.GetSnapshot()), Code).Operation);

        // 决策 2：疼痛升级后暂休（原子转交 Rest，Code 保留原 ID 与进度）
        await runtime.AdvanceToAsync(Min(25));
        await Ok(body, PerceptionCommands.Report(Id(), StimulusKind.Persistent, "abdominal_pain", 2,
            StimulusIntensity.Severe, "interoceptive", "worse"));
        await host.EnqueueAsync(Id(), Id(), "s-pain-2", [CognitionTrigger.FromStimulus(painId, 2, StimulusIntensity.Severe)]);
        using (var t2 = await host.TryClaimNextAsync())
        {
            await t2!.CompleteAsync(new CognitionDecision(
                new IntentionId("int-rest"), CognitionActionKind.SwitchActivity, "take_rest",
                TargetActivity: Rest, TargetDefinition: "rest", TargetMode: ExecutionMode.Foreground,
                Displacement: ActivityDisplacement.Suspend, Recovery: ResumePolicy.PreferResume));
        }
        Assert.Equal(Rest, act.Read(runtime.GetSnapshot()).Foreground);
        Assert.Equal(ExecutionMode.Paused, Find(act.Read(runtime.GetSnapshot()), Code).Activity.Mode);
        await Ok(life, LifeActivityCommands.Complete(Id(), Rest));

        // 决策 3：T10 请假 -> 结束并结算 WorkShift，Code 按策略暂停或取消，独立工作目标 ship-m1 完整保留
        await runtime.AdvanceToAsync(Min(35));
        await Ok(body, PerceptionCommands.Report(Id(), StimulusKind.Persistent, "abdominal_pain", 3,
            StimulusIntensity.Severe, "interoceptive", "persistent"));
        await host.EnqueueAsync(Id(), Id(), "s-pain-3", [CognitionTrigger.FromStimulus(painId, 3, StimulusIntensity.Severe)]);
        using (var t3 = await host.TryClaimNextAsync())
        {
            Assert.Single(t3!.Frame.ActiveGoals);
            await t3.CompleteAsync(new CognitionDecision(
                new IntentionId("int-leave"), CognitionActionKind.TakeLeave, "sick_leave",
                TargetActivity: Code, LeaveContext: Shift, KeepActivityPausedOnLeave: keepCodePausedOnLeave,
                PreservedGoalKey: "ship-m1", GoalProgressNote: "paused_at_25m"));
        }

        var finalSnap = runtime.GetSnapshot();
        var actView = act.Read(finalSnap);
        Assert.Equal(Min(35), Assert.Single(actView.Contexts).EndedAt);
        Assert.Equal(ActivityLifecycle.Ongoing, Find(actView, Music).Activity.Lifecycle);
        var codeState = Find(actView, Code).Activity;
        if (keepCodePausedOnLeave)
        {
            Assert.Equal(ActivityLifecycle.Ongoing, codeState.Lifecycle);
            Assert.Equal(ExecutionMode.Paused, codeState.Mode);
            Assert.Null(codeState.Context);
        }
        else
        {
            Assert.Equal(ActivityLifecycle.Abandoned, codeState.Lifecycle);
        }
        var goal = Assert.Single(cog.Read(finalSnap).Goals);
        Assert.Equal("ship-m1", goal.Key);
        Assert.Equal(LifeGoalStatus.Active, goal.Status);
        Assert.Equal("paused_at_25m", goal.ProgressNote);
    }

    /// <summary>T11：排队期间刺激消失则在领取前取消且不伪造 Observation；多原因合并仅交付仍有效的刺激。</summary>
    [Fact]
    public async Task StimulusVanishesBeforeClaim_CancelsWithoutObservation_AndCoalescingFiltersStale()
    {
        var (act, per, att, cog, facts, runtime) = CreateRig();
        await using var _ = runtime;
        var life = runtime.Bind(Life);
        var body = runtime.Bind(Body);
        var mail = runtime.Bind(Mail);
        using var host = new ScriptedCognitionHost(runtime, life, cog);

        await Ok(life, LifeActivityCommands.Initialize(Id(), "office"));
        await Ok(life, LifeActivityCommands.Start(Id(), Code, "coding", ExecutionMode.Foreground));

        var painId = PerceptionCommands.SignalId(Body, StimulusKind.Persistent, "twinge");
        await Ok(body, PerceptionCommands.Report(Id(), StimulusKind.Persistent, "twinge", 1, StimulusIntensity.Medium, "somatic"));
        var req1 = Id();
        await host.EnqueueAsync(Id(), req1, "s-twinge", [CognitionTrigger.FromStimulus(painId, 1, StimulusIntensity.Medium)]);
        await Ok(body, PerceptionCommands.Withdraw(Id(), StimulusKind.Persistent, "twinge", 2));

        var staleTurn = await host.TryClaimNextAsync();
        Assert.Null(staleTurn);
        Assert.Empty(per.ReadHistory(runtime.GetSnapshot()));
        Assert.Equal(Code, act.Read(runtime.GetSnapshot()).Foreground);
        Assert.Equal(CognitionRequestStatus.CancelledStale, Assert.Single(cog.Read(runtime.GetSnapshot()).History).Status);
        Assert.False(host.Queue.Find(req1)!.RetainsSlot);

        // 多原因合并：twinge 再次消失，msg 仍有效 -> 仅交付 msg
        await Ok(body, PerceptionCommands.Report(Id(), StimulusKind.Persistent, "twinge", 3, StimulusIntensity.Medium, "somatic"));
        await Ok(mail, PerceptionCommands.Report(Id(), StimulusKind.Notification, "msg", 1, StimulusIntensity.High, "chat"));
        var msgId = PerceptionCommands.SignalId(Mail, StimulusKind.Notification, "msg");
        await host.EnqueueAsync(Id(), Id(), "s-merged", [
            CognitionTrigger.FromStimulus(painId, 3, StimulusIntensity.Medium, "pain"),
            CognitionTrigger.FromStimulus(msgId, 1, StimulusIntensity.High, "mail")
        ]);
        await Ok(body, PerceptionCommands.Withdraw(Id(), StimulusKind.Persistent, "twinge", 4));

        using var partialTurn = await host.TryClaimNextAsync();
        Assert.NotNull(partialTurn);
        Assert.Equal(msgId, Assert.Single(partialTurn!.Frame.DeliveredObservations).Stimulus);
        Assert.Equal(msgId, Assert.Single(per.ReadHistory(runtime.GetSnapshot())).Stimulus);
        await partialTurn.CompleteAsync(new CognitionDecision(new IntentionId("int-ok"), CognitionActionKind.ContinuePrevious, "back"));
    }

    /// <summary>T14：认知执行中发生硬失能，不等待模型立即清理受影响活动与认知资源，无关播放器继续，迟到结果被拒绝。</summary>
    [Fact]
    public async Task IncapacityDuringCognition_InvalidatesImmediately_AndRejectsLateResult()
    {
        var (act, per, att, cog, facts, runtime) = CreateRig();
        await using var _ = runtime;
        var life = runtime.Bind(Life);
        var mail = runtime.Bind(Mail);
        using var host = new ScriptedCognitionHost(runtime, life, cog);

        await Ok(life, LifeActivityCommands.Initialize(Id(), "office"));
        await Ok(life, LifeActivityCommands.Start(Id(), Music, "player", ExecutionMode.Background));
        await Ok(life, LifeActivityCommands.Start(Id(), Code, "coding", ExecutionMode.Foreground));

        await Ok(mail, PerceptionCommands.Report(Id(), StimulusKind.Notification, "m1", 1, StimulusIntensity.High, "chat"));
        await Ok(mail, PerceptionCommands.Report(Id(), StimulusKind.Notification, "m2", 2, StimulusIntensity.High, "chat"));
        var m1 = PerceptionCommands.SignalId(Mail, StimulusKind.Notification, "m1");
        var m2 = PerceptionCommands.SignalId(Mail, StimulusKind.Notification, "m2");
        await host.EnqueueAsync(Id(), Id(), "s-1", [CognitionTrigger.FromStimulus(m1, 1, StimulusIntensity.High)]);
        using var inFlight = await host.TryClaimNextAsync();
        Assert.NotNull(inFlight);
        await host.EnqueueAsync(Id(), Id(), "s-2", [CognitionTrigger.FromStimulus(m2, 2, StimulusIntensity.High)]);

        // 硬失能直接执行，不等待正在运行的脚本执行器
        await Ok(life, ApplyIncapacity(Id(), [Code], "fainted"));
        var afterDrop = runtime.GetSnapshot();
        Assert.True(cog.Read(afterDrop).Incapacitated);
        Assert.Null(cog.Read(afterDrop).ActiveTurn);
        Assert.Empty(cog.Read(afterDrop).QueuedTurns);
        Assert.Equal(2, cog.Read(afterDrop).History.Count(h => h.Status == CognitionRequestStatus.Invalidated));
        Assert.Empty(afterDrop.GetResourceAllocations(act.ForegroundResource));
        Assert.Equal(ActivityLifecycle.Failed, Find(act.Read(afterDrop), Code).Activity.Lifecycle);
        Assert.Equal(ActivityLifecycle.Ongoing, Find(act.Read(afterDrop), Music).Activity.Lifecycle);

        // 失能期间拒绝新认知入队
        var (blocked, _) = await host.EnqueueAsync(Id(), Id(), "s-blocked",
            [CognitionTrigger.FromStimulus(m2, 2, StimulusIntensity.High)]);
        Assert.Equal(RuntimeCommandStatus.Rejected, blocked.Status);

        // 慢执行器无视取消强行回流结果 -> 必须 ResultRejected 且快照逐引用不变，物理槽释放
        var lateReceipt = await inFlight!.CompleteAsync(new CognitionDecision(
            new IntentionId("int-late"), CognitionActionKind.SwitchActivity, "reply_ghost",
            TargetActivity: Reply, TargetDefinition: "reply", TargetMode: ExecutionMode.Foreground),
            abortIfLeaseNotDelivered: false);
        Assert.Equal(ExecutionStatus.ResultRejected, lateReceipt.Status);
        Assert.False(lateReceipt.RetainsSlot);
        Assert.Same(afterDrop, runtime.GetSnapshot());

        // 恢复能力后不自动复活终态任务
        await Ok(life, RestoreCapability(Id(), "awake"));
        Assert.False(cog.Read(runtime.GetSnapshot()).Incapacitated);
        Assert.Equal(ActivityLifecycle.Failed, Find(act.Read(runtime.GetSnapshot()), Code).Activity.Lifecycle);
    }

    /// <summary>T02：显式 Pending 等待不占任何资源；满足条件可激活，前置失效或到期自动撤销且无幽灵占用。</summary>
    [Fact]
    public async Task ExplicitPendingActivity_HoldsZeroResources_ActivatesOrCancelsOnInvalidation()
    {
        var act = CreateActivities();
        await using var runtime = new RuntimeCoordinator(Origin, act.Commands,
            new RuntimeBoundaryOptions(intervals: [act.Interval]));
        var life = runtime.Bind(Life);

        await Ok(life, LifeActivityCommands.Initialize(Id(), "office"));
        await Ok(life, LifeActivityCommands.Start(Id(), Code, "coding", ExecutionMode.Foreground));

        // 显式等待 Reply：Created / Pending，零资源占用
        await Ok(life, LifeActivityCommands.StartPending(Id(), Reply, "reply", "wait_focus", "fg_free", Min(10)));
        var waitSnap = runtime.GetSnapshot();
        var pendingLink = Find(act.Read(waitSnap), Reply);
        Assert.Equal(ActivityLifecycle.Created, pendingLink.Activity.Lifecycle);
        Assert.Null(pendingLink.Activity.Mode);
        Assert.Null(pendingLink.Activity.StartedAt);
        Assert.Equal(OperationStatus.Pending, waitSnap.FindOperation(pendingLink.Operation)!.Status);
        Assert.Empty(waitSnap.GetAllocations(pendingLink.Operation));

        // 前景被占时激活拒绝
        Assert.Equal(RuntimeCommandStatus.Rejected,
            (await life.ExecuteAsync(LifeActivityCommands.ActivatePending(Id(), Reply, ExecutionMode.Foreground))).Status);

        // 释放前景后激活成功
        await Ok(life, LifeActivityCommands.Complete(Id(), Code));
        await runtime.AdvanceToAsync(Min(2));
        await Ok(life, LifeActivityCommands.ActivatePending(Id(), Reply, ExecutionMode.Foreground));
        var activeLink = Find(act.Read(runtime.GetSnapshot()), Reply);
        Assert.Equal(ActivityLifecycle.Ongoing, activeLink.Activity.Lifecycle);
        Assert.Equal(Min(2), activeLink.Activity.StartedAt);

        // 另一项需要 office 地点的 Pending 在离开 office 后自动撤销；第三项在 TTL 边界自动到期撤销
        var waitOffice = new ActivityId("wait_office");
        var waitExpire = new ActivityId("wait_expire");
        await Ok(life, LifeActivityCommands.StartPending(Id(), waitOffice, "office_task", "wait_slot", "slot", Min(20)));
        await Ok(life, LifeActivityCommands.StartPending(Id(), waitExpire, "phone", "wait_break", "break", Min(5)));
        await runtime.AdvanceToAsync(Min(5));
        Assert.Equal(ActivityLifecycle.Abandoned, Find(act.Read(runtime.GetSnapshot()), waitExpire).Activity.Lifecycle);
        await Ok(life, LifeActivityCommands.Move(Id(), "home"));
        Assert.Equal(ActivityLifecycle.Abandoned, Find(act.Read(runtime.GetSnapshot()), waitOffice).Activity.Lifecycle);
        Assert.Empty(runtime.GetSnapshot().GetAllocations(Find(act.Read(runtime.GetSnapshot()), waitOffice).Operation));

        // 边界反例：Pending 到期时刻与 Context.Due 完全重合时不发生定时器冲突或状态漂移
        var waitAtShiftEnd = new ActivityId("wait_shift_end");
        await Ok(life, LifeActivityCommands.OpenContext(Id(), Shift, "work-shift", due: Min(15)));
        await Ok(life, LifeActivityCommands.StartPending(Id(), waitAtShiftEnd, "phone", "wait_due", "due", Min(15), Shift));
        await runtime.AdvanceToAsync(Min(15));
        var endSnap = runtime.GetSnapshot();
        Assert.Equal(ActivityLifecycle.Abandoned, Find(act.Read(endSnap), waitAtShiftEnd).Activity.Lifecycle);
        Assert.Equal(OperationStatus.Cancelled, endSnap.FindOperation(Find(act.Read(endSnap), waitAtShiftEnd).Operation)!.Status);
        Assert.Equal(Min(15), Assert.Single(act.Read(endSnap).Contexts).EndedAt);
    }

    private static (LifeActivityModule Act, PerceptionModule Per, AttentionModule Att, CognitionModule Cog,
        List<RuntimeFact> Facts, RuntimeCoordinator Runtime) CreateRig(CognitionOptions? options = null)
    {
        var act = CreateActivities();
        var per = CreatePerception();
        var att = new AttentionModule(Life, per, act, bodyOwner: Body);
        var cog = new CognitionModule(act, per, att, options);
        var setMail = new RuntimeCommandRegistration(MailboxDomain, "mail.set", (tx, cmd) =>
        {
            tx.SetState("msg", cmd.Payload!.Value);
            return true;
        });
        var facts = new List<RuntimeFact>();
        var runtime = new RuntimeCoordinator(Origin,
            [.. act.Commands, .. per.Commands, .. att.Commands, .. cog.Commands, setMail],
            new RuntimeBoundaryOptions(
                intervals: [act.Interval],
                observers: [f => { facts.Add(f); return ValueTask.CompletedTask; }]));
        return (act, per, att, cog, facts, runtime);
    }

    private static LifeActivityModule CreateActivities() => new(Life, [
        new("coding", [
            new(ExecutionMode.Foreground, new(80, 65, 5, 55, 25, true), workPerTick: 1),
            new(ExecutionMode.Degraded, new(35, 30, 5, 20, 15, false), workPerTick: 1)
        ], workUnit: "loc"),
        new("drama", [new(ExecutionMode.Foreground, new(45, 75, 65, 45, 0, true), workPerTick: 1)], workUnit: "frame"),
        new("reply", [new(ExecutionMode.Foreground, new(55, 45, 0, 70, 25, true))]),
        new("chat", [new(ExecutionMode.Foreground, new(55, 45, 0, 70, 25, true))]),
        new("phone", [new(ExecutionMode.Foreground, new(35, 60, 20, 20, 20, true))]),
        new("rest", [new(ExecutionMode.Foreground, new(10, 0, 0, 0, 0, true))]),
        new("office_task", [new(ExecutionMode.Foreground, new(50, 30, 0, 20, 10, true))], requiredPlace: "office"),
        new("player", [new(ExecutionMode.Background, new(0, 0, 0, 0, 0, false),
            physical: [new(Speaker, new("slot", 1))])], canPause: false)
    ], [new(Speaker, ResourceKind.Exclusive, new("slot", 1))]);

    private static PerceptionModule CreatePerception() => new(Life, [
        new(Body, [StimulusKind.Persistent, StimulusKind.Transient]),
        new(Mail, [StimulusKind.Notification])
    ]);

    private static ActivityOperationLink Find(LifeActivityView view, ActivityId id) =>
        Assert.Single(view.Activities, x => x.Activity.Id == id);
    private static Guid Id() => Guid.NewGuid();
    private static DateTimeOffset Min(int m) => Origin.AddMinutes(m);
    private static DateTimeOffset Sec(int s) => Origin.AddSeconds(s);
    private static async Task Ok(RuntimeClient client, RuntimeCommand cmd) =>
        Assert.Equal(RuntimeCommandStatus.Success, (await client.ExecuteAsync(cmd)).Status);

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _ticks = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
    }
}
