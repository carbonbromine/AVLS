// ============================================================================
// 模块分层：A4 - 全栈集成验收、重放、多天快进与诊断 (Avls.Life.Core.Tests)
// 文件职责：端到端串联 A1+A2a+A2b+A3+K1/K2/K3，验收 A06–A07、A18–A19、
//           T01、T03–T05、T07、T12–T13 与 §12.2 可解释诊断轨迹。
// ============================================================================

using System.Text;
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

namespace Avls.Life.Core.Tests;

/// <summary>M1 V2 全栈集成验收测试（A4）。</summary>
public sealed class IntegrationAcceptanceTests
{
    private static readonly NamespaceId Life = new("life");
    private static readonly NamespaceId Body = new("body");
    private static readonly NamespaceId Mail = new("mail");
    private static readonly NamespaceId Calendar = new("calendar");
    private static readonly NamespaceId Mood = new("mood");
    private static readonly ResourceId Speaker = new(Life, "devices", "speaker");
    private static readonly DateTimeOffset Origin = new(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);

    /// <summary>A18：同 seed、同逻辑输入与同记录脚本决策两次独立运行，状态/焦点/分配/Q-B-K/请求/事实逐字节一致。</summary>
    [Fact]
    public async Task DeterministicReplay_SameSeedAndInputs_ProducesIdenticalFullStackTrace()
    {
        var run1 = await RunWorkdaySimulationAsync(seed: 1337);
        var run2 = await RunWorkdaySimulationAsync(seed: 1337);

        Assert.Equal(run1, run2);
        Assert.Contains("SelectedForCognition", run1, StringComparison.Ordinal);
        Assert.Contains("ActionRejected", run1, StringComparison.Ordinal);
        Assert.Contains("Completed", run1, StringComparison.Ordinal);
    }

    /// <summary>A19：连续 7 天（168 虚拟小时）快进压力验收——活跃刺激、观察历史、修饰器、动机、认知历史与预算全部严格有界，零超配、零过期观察、零僵尸任务。</summary>
    [Fact]
    public async Task SevenDayVirtualFastForward_RemainsStrictlyBoundedAndConservesResources()
    {
        const int maxActivePerSource = 12;
        const int obsHistoryCap = 32;
        const int maxModifiersPerSource = 8;
        const int cogHistoryCap = 24;
        const int maxCogPerHour = 4;

        var profile = new AttentionProfile(
            maxModifiersPerSource: maxModifiersPerSource,
            maxActiveMotivations: 16,
            internalOpportunityInterval: TimeSpan.FromMinutes(20),
            budgetWindow: TimeSpan.FromHours(1),
            maxCognitionRequestsPerWindow: maxCogPerHour);
        var cogOpts = new CognitionOptions(maxPendingRequests: 4, historyCapacity: cogHistoryCap);
        var (act, per, att, cog, runtime) = CreateStack(profile, cogOpts, maxActivePerSource, obsHistoryCap);
        await using var _ = runtime;
        var life = runtime.Bind(Life);
        var body = runtime.Bind(Body);
        var mail = runtime.Bind(Mail);
        var cal = runtime.Bind(Calendar);
        var mood = runtime.Bind(Mood);
        using var host = new ScriptedCognitionHost(runtime, life, cog,
            new RuntimeExecutionOptions(parallelism: 1, pendingCapacity: 8, historyCapacity: 32));

        await Ok(life, LifeActivityCommands.Initialize(Guid.NewGuid(), "office"));
        var music = new ActivityId("bg_music");
        await Ok(life, LifeActivityCommands.Start(Guid.NewGuid(), music, "player", ExecutionMode.Background));

        var rng = new Random(9001);
        long bodyRev = 0, mailRev = 0, calRev = 0, baseRev = 0, motRev = 0;
        var observedWithExpiry = new Dictionary<(string Id, long Rev), DateTimeOffset?>();
        var dims = new[]
        {
            new ResourceId(Life, "subject", "executive"),
            new ResourceId(Life, "subject", "visual"),
            new ResourceId(Life, "subject", "auditory"),
            new ResourceId(Life, "subject", "verbal"),
            new ResourceId(Life, "subject", "motor"),
            act.ForegroundResource
        };

        var breakMot = new MotivationId("mind:break");
        var now = Origin;

        // 7 天 * 24 小时 * 每 30 分钟一步 = 336 逻辑步（覆盖 168 虚拟小时）
        for (var step = 1; step <= 7 * 48; step++)
        {
            now = Origin.AddMinutes(step * 30);
            await runtime.AdvanceToAsync(now);

            var day = (step - 1) / 48;
            var slotInDay = (step - 1) % 48;
            var shiftId = new ContextId($"shift_d{day}");
            var workId = new ActivityId($"work_d{day}");

            if (slotInDay == 0)
            {
                await Ok(life, LifeActivityCommands.OpenContext(Guid.NewGuid(), shiftId, "work-shift",
                    due: now.AddHours(8), place: "office"));
                await Ok(life, LifeActivityCommands.Start(Guid.NewGuid(), workId, "coding", ExecutionMode.Foreground, shiftId));
            }

            // 持续产生瞬时、通知、义务、修饰器与单一疲劳基线
            var fatigue = Math.Round((decimal)(slotInDay < 16 ? slotInDay / 20.0 : 0.15), 2);
            var sleeping = slotInDay >= 32;
            await Ok(body, AttentionCommands.UpdateBaseline(Guid.NewGuid(),
                new(fatigue, sleeping ? 0.00m : 0.50m, sleeping ? 0.00m : 0.50m,
                    isSleepingOrUnresponsive: sleeping, sourceRevision: ++baseRev)));

            var transientExp = now.AddMinutes(15);
            var tVer = ++bodyRev;
            await body.ExecuteAsync(PerceptionCommands.Report(Guid.NewGuid(), StimulusKind.Transient,
                $"noise_{step}", tVer, StimulusIntensity.Low, "auditory", expires: transientExp));
            observedWithExpiry[(PerceptionCommands.SignalId(Body, StimulusKind.Transient, $"noise_{step}", tVer).Value, tVer)] = transientExp;

            var mailKey = $"thread_{rng.Next(0, 20)}";
            var mExp = now.AddMinutes(45);
            var mVer = ++mailRev;
            await mail.ExecuteAsync(PerceptionCommands.Report(Guid.NewGuid(), StimulusKind.Notification,
                mailKey, mVer, rng.Next(0, 3) == 0 ? StimulusIntensity.High : StimulusIntensity.Low, "chat", expires: mExp));
            observedWithExpiry[(PerceptionCommands.SignalId(Mail, StimulusKind.Notification, mailKey).Value, mVer)] = mExp;

            if (step % 6 == 0)
            {
                var due = now.AddHours(1);
                var cVer = ++calRev;
                await cal.ExecuteAsync(PerceptionCommands.Report(Guid.NewGuid(), StimulusKind.Obligation,
                    $"sync_{step}", cVer, StimulusIntensity.Medium, "due", deadline: due));
                observedWithExpiry[(PerceptionCommands.SignalId(Calendar, StimulusKind.Obligation, $"sync_{step}").Value, cVer)] = due;
            }

            await mood.ExecuteAsync(AttentionCommands.UpsertModifier(Guid.NewGuid(), $"m_{step % 10}",
                AttentionModifierScope.Barrier, (step % 2 == 0 ? 0.05m : -0.05m), "ambient", expiresAt: now.AddMinutes(60)));

            await life.ExecuteAsync(AttentionCommands.UpsertMotivation(Guid.NewGuid(), breakMot, "mind",
                "desire_for_break", ++motRev, fatigue >= 0.50m ? StimulusIntensity.High : StimulusIntensity.Low,
                expiresAt: now.AddMinutes(40), urgency: fatigue, relevance: 0.30m, attraction: 0.60m, novelty: 0.20m));

            await Ok(life, AttentionCommands.Evaluate(Guid.NewGuid()));
            var eval = att.Read(runtime.GetSnapshot()).LastEvaluation!;

            // 若有获选的显式认知候选且处于清醒，走 K3 租约完成一次有界脚本回合
            var topCog = eval.Selected.FirstOrDefault(x => x.Outcome == CandidateOutcome.SelectedForCognition);
            if (topCog is not null && !sleeping)
            {
                var trigger = topCog.IsInternal
                    ? CognitionTrigger.FromMotivation(topCog.Motivation!.Value, topCog.Revision, topCog.Intensity)
                    : CognitionTrigger.FromStimulus(topCog.Stimulus!.Value, topCog.Revision, topCog.Intensity);
                var reqId = Guid.NewGuid();
                var (enq, adm) = await host.EnqueueAsync(Guid.NewGuid(), reqId, $"day-{day}", [trigger]);
                if (enq.Status == RuntimeCommandStatus.Success && adm?.Admission == ExecutionAdmission.Enqueued)
                {
                    using var turn = await host.TryClaimNextAsync();
                    if (turn is not null)
                    {
                        if (step % 11 == 0)
                        {
                            await turn.AbortAsync("simulated_timeout");
                        }
                        else if (turn.Frame.InterruptedActivity is not null)
                        {
                            await turn.CompleteAsync(new CognitionDecision(
                                new IntentionId($"int_{step}"), CognitionActionKind.ContinuePrevious, "keep_going",
                                RecordDismissFeedback: true, HabituationDelta: 0.05m,
                                CooldownTicks: TimeSpan.FromMinutes(30).Ticks));
                        }
                        else
                        {
                            await turn.CompleteAsync(new CognitionDecision(
                                new IntentionId($"int_{step}"), CognitionActionKind.NoOp, "ack_idle"));
                        }
                    }
                }
            }

            // 每步严格断言：有界内存、资源守恒（零超配）、零过期观察、零认知风暴
            var snap = runtime.GetSnapshot();
            var liveStimuli = per.ReadCurrent(snap);
            Assert.True(liveStimuli.Length <= maxActivePerSource * 3);
            Assert.All(liveStimuli, s => Assert.True(s.Record.ExpiresAt is null || s.Record.ExpiresAt > snap.Now));

            var obsHist = per.ReadHistory(snap);
            Assert.True(obsHist.Length <= obsHistoryCap);
            foreach (var o in obsHist)
            {
                if (observedWithExpiry.TryGetValue((o.Stimulus.Value, o.SourceRevision), out var exp) && exp is not null)
                    Assert.True(o.NoticedAt < exp, $"过期刺激 {o.Stimulus} 不得进入观察历史。");
            }

            var attView = att.Read(snap);
            Assert.True(attView.Modifiers.Length <= maxModifiersPerSource);
            Assert.True(attView.Motivations.Length <= 16);
            Assert.True(attView.RecentCognitionCount <= maxCogPerHour);

            var cogView = cog.Read(snap);
            Assert.Null(cogView.ActiveTurn);
            Assert.True(cogView.QueuedTurns.Length <= 4);
            Assert.True(cogView.History.Length <= cogHistoryCap);

            foreach (var res in dims)
            {
                var info = snap.FindResource(res)!;
                var used = snap.GetResourceAllocations(res).Sum(a => a.Amount.Ticks);
                Assert.InRange(used, 0, info.Capacity.Ticks);
            }
        }

        // 第 7 天结束后快进 2 小时：所有瞬时/通知/义务/修饰器/班次均自然清零，仅独立播放器仍在运行
        await runtime.AdvanceToAsync(now.AddHours(2));
        var endSnap = runtime.GetSnapshot();
        Assert.Empty(per.ReadCurrent(endSnap));
        Assert.Empty(att.Read(endSnap).Modifiers);
        Assert.Empty(att.Read(endSnap).Motivations);
        Assert.Empty(endSnap.GetResourceAllocations(act.ForegroundResource));
        var ongoing = act.Read(endSnap).Activities.Where(a => a.Activity.Lifecycle == ActivityLifecycle.Ongoing).ToArray();
        Assert.Equal(music, Assert.Single(ongoing).Activity.Id);
    }

    /// <summary>T12：多个暂停活动时不强制 LIFO，按明确关联与策略选择性恢复，绝不误恢复无关活动。</summary>
    [Fact]
    public async Task MultiplePausedActivities_RecoverSelectivelyWithoutForcedLifo()
    {
        var (act, _, _, _, runtime) = CreateStack();
        await using var _ = runtime;
        var life = runtime.Bind(Life);

        var book = new ActivityId("book");
        var drama = new ActivityId("drama");
        var code = new ActivityId("code");
        var reply = new ActivityId("reply");
        var trigDrama = new IntentionId("trig-drama");
        var trigCode = new IntentionId("trig-code");

        await Ok(life, LifeActivityCommands.Initialize(Guid.NewGuid(), "home"));
        await Ok(life, LifeActivityCommands.Start(Guid.NewGuid(), book, "drama", ExecutionMode.Foreground));
        await Ok(life, LifeActivityCommands.Switch(Guid.NewGuid(), drama, "drama", ExecutionMode.Foreground,
            previous: book, displacement: ActivityDisplacement.Suspend, recovery: ResumePolicy.PreferResume));
        await Ok(life, LifeActivityCommands.Switch(Guid.NewGuid(), code, "coding", ExecutionMode.Foreground,
            previous: drama, displacement: ActivityDisplacement.Suspend, trigger: trigDrama,
            recovery: ResumePolicy.AutoResume, validUntil: Origin.AddHours(1)));
        await Ok(life, LifeActivityCommands.Switch(Guid.NewGuid(), reply, "reply", ExecutionMode.Foreground,
            previous: code, displacement: ActivityDisplacement.Suspend, trigger: trigCode,
            recovery: ResumePolicy.AutoResume, validUntil: Origin.AddHours(1)));
        await Ok(life, LifeActivityCommands.Complete(Guid.NewGuid(), reply));

        // 三个均处于 Paused；先显式恢复最早的 book（非 LIFO），其余两个保持 Paused
        await Ok(life, LifeActivityCommands.Resume(Guid.NewGuid(), book, ExecutionMode.Foreground));
        var v1 = act.Read(runtime.GetSnapshot());
        Assert.Equal(book, v1.Foreground);
        Assert.Equal(ExecutionMode.Paused, v1.Activities.Single(a => a.Activity.Id == drama).Activity.Mode);
        Assert.Equal(ExecutionMode.Paused, v1.Activities.Single(a => a.Activity.Id == code).Activity.Mode);

        // 再挂起 book，用错误触发关联恢复 drama 必须拒绝；用正确 trigDrama 恢复中间项 drama，code 与 book 仍暂停
        await Ok(life, LifeActivityCommands.Switch(Guid.NewGuid(), new ActivityId("tmp"), "rest", ExecutionMode.Foreground,
            previous: book, displacement: ActivityDisplacement.Suspend, recovery: ResumePolicy.PreferResume));
        await Ok(life, LifeActivityCommands.Complete(Guid.NewGuid(), new ActivityId("tmp")));
        var rev = runtime.GetSnapshot().Revision;
        Assert.Equal(RuntimeCommandStatus.Rejected, (await life.ExecuteAsync(
            LifeActivityCommands.Resume(Guid.NewGuid(), drama, ExecutionMode.Foreground, automatic: true, trigger: trigCode, revision: rev))).Status);
        await Ok(life, LifeActivityCommands.Resume(Guid.NewGuid(), drama, ExecutionMode.Foreground,
            automatic: true, trigger: trigDrama, revision: rev));
        var v2 = act.Read(runtime.GetSnapshot());
        Assert.Equal(drama, v2.Foreground);
        Assert.Equal(ExecutionMode.Paused, v2.Activities.Single(a => a.Activity.Id == code).Activity.Mode);
        Assert.Equal(ExecutionMode.Paused, v2.Activities.Single(a => a.Activity.Id == book).Activity.Mode);
    }

    /// <summary>T03 + T13：竞争版本冲突与转交计划资源失败均零部分暂停、零半占用、零领域/内核状态漂移。</summary>
    [Fact]
    public async Task CompetingRevisionAndFailedHandoff_LeaveZeroPartialMutationOrLedgerDrift()
    {
        var (act, per, att, cog, runtime) = CreateStack();
        await using var _ = runtime;
        var life = runtime.Bind(Life);
        var mail = runtime.Bind(Mail);
        using var host = new ScriptedCognitionHost(runtime, life, cog);

        var music = new ActivityId("music");
        var code = new ActivityId("code");
        var loudCall = new ActivityId("loud_call");

        await Ok(life, LifeActivityCommands.Initialize(Guid.NewGuid(), "office"));
        await Ok(life, LifeActivityCommands.Start(Guid.NewGuid(), music, "player", ExecutionMode.Background));
        await Ok(life, LifeActivityCommands.Start(Guid.NewGuid(), code, "coding", ExecutionMode.Foreground));
        var beforeConflict = runtime.GetSnapshot();

        // T03：直接切换至冲突独占物理设备 Speaker（被不可暂停 player 持有）-> 拒绝且原快照逐引用不变
        var resConflict = await life.ExecuteAsync(LifeActivityCommands.Switch(Guid.NewGuid(), loudCall, "speaker_call",
            ExecutionMode.Foreground, previous: code, displacement: ActivityDisplacement.Suspend));
        Assert.Equal(RuntimeCommandStatus.Rejected, resConflict.Status);
        Assert.Same(beforeConflict, runtime.GetSnapshot());

        // T13：过期 revision 冲突返回 Conflict(revision_mismatch) 且全模块快照不变
        var stale = await life.ExecuteAsync(LifeActivityCommands.Complete(Guid.NewGuid(), code, revision: beforeConflict.Revision - 1));
        Assert.Equal(RuntimeCommandStatus.Conflict, stale.Status);
        Assert.Equal("revision_mismatch", stale.Code);
        Assert.Same(beforeConflict, runtime.GetSnapshot());

        // 认知转交阶段目标活动争夺不可暂停设备的 Speaker -> 原子拒绝动作并释放认知资源，零半启动与账本漂移
        await Ok(mail, PerceptionCommands.Report(Guid.NewGuid(), StimulusKind.Notification, "call", 1, StimulusIntensity.High, "chat"));
        var callStim = PerceptionCommands.SignalId(Mail, StimulusKind.Notification, "call");
        await host.EnqueueAsync(Guid.NewGuid(), Guid.NewGuid(), "s-call", [CognitionTrigger.FromStimulus(callStim, 1, StimulusIntensity.High)]);
        using (var turn = await host.TryClaimNextAsync())
        {
            await turn!.CompleteAsync(new CognitionDecision(
                new IntentionId("int-loud"), CognitionActionKind.SwitchActivity, "answer_speaker",
                TargetActivity: loudCall, TargetDefinition: "speaker_call", TargetMode: ExecutionMode.Foreground));
        }

        var after = runtime.GetSnapshot();
        var view = act.Read(after);
        Assert.Equal(CognitionRequestStatus.ActionRejected, Assert.Single(cog.Read(after).History).Status);
        Assert.DoesNotContain(view.Activities, a => a.Activity.Id == loudCall);
        Assert.Empty(after.GetResourceAllocations(act.ForegroundResource));
        // 核对每一项领域活动与 Kernel OperationLedger 一一对应无漂移
        foreach (var link in view.Activities)
        {
            var op = after.FindOperation(link.Operation)!;
            if (link.Activity.Lifecycle == ActivityLifecycle.Ongoing && link.Activity.Mode == ExecutionMode.Paused)
                Assert.Equal(OperationStatus.Paused, op.Status);
            else if (link.Activity.Lifecycle == ActivityLifecycle.Ongoing)
                Assert.Equal(OperationStatus.Running, op.Status);
        }
        Assert.Equal(view.Activities.Single(a => a.Activity.Id == music).Operation,
            Assert.Single(after.GetResourceAllocations(Speaker)).Operation);
    }

    /// <summary>端到端场景二闭环（T01 → T04 → T05 → A06 → A07 恢复成本 → T07 满足反馈）+ §12.2 完整可解释归因核对。</summary>
    [Fact]
    public async Task EndToEndFatigueBreakRecoveryLoop_AndExplainableDiagnostics()
    {
        var (act, per, att, cog, runtime) = CreateStack();
        await using var _ = runtime;
        var life = runtime.Bind(Life);
        var body = runtime.Bind(Body);
        using var host = new ScriptedCognitionHost(runtime, life, cog);

        var shift = new ContextId("shift");
        var code = new ActivityId("code");
        var music = new ActivityId("music");
        var phone = new ActivityId("phone");
        var breakMot = new MotivationId("mind:desire_for_break");
        var breakKey = AttentionCommands.MotivationKey(breakMot);

        await Ok(life, LifeActivityCommands.Initialize(Guid.NewGuid(), "office"));
        await Ok(life, LifeActivityCommands.OpenContext(Guid.NewGuid(), shift, "work-shift", due: Origin.AddHours(4), place: "office"));
        await Ok(life, LifeActivityCommands.Start(Guid.NewGuid(), music, "player", ExecutionMode.Background));
        await Ok(life, LifeActivityCommands.Start(Guid.NewGuid(), code, "coding", ExecutionMode.Foreground, shift));
        var codeOp = act.Read(runtime.GetSnapshot()).Activities.Single(a => a.Activity.Id == code).Operation;

        // 1. T01：未突破屏障，零手机任务
        await Ok(body, AttentionCommands.UpdateBaseline(Guid.NewGuid(), new(0.10m, 0.80m, 0.80m, sourceRevision: 1)));
        await Ok(life, AttentionCommands.UpsertMotivation(Guid.NewGuid(), breakMot, "mind", "desire_for_break", 1,
            StimulusIntensity.Low, urgency: 0.10m, relevance: 0.10m, attraction: 0.30m, novelty: 0.10m));
        await Ok(life, AttentionCommands.Evaluate(Guid.NewGuid()));
        Assert.Empty(att.Read(runtime.GetSnapshot()).LastEvaluation!.Selected);
        Assert.DoesNotContain(act.Read(runtime.GetSnapshot()).Activities, a => a.Activity.Id == phone);

        // 2. T04：跨界但 AI 决定继续工作 -> 无摸鱼任务，旧版被忽略抑制
        await runtime.AdvanceToAsync(Origin.AddMinutes(30));
        await Ok(body, AttentionCommands.UpdateBaseline(Guid.NewGuid(), new(0.60m, 0.40m, 0.40m, boredom: 0.50m, sourceRevision: 2)));
        await Ok(life, AttentionCommands.UpsertMotivation(Guid.NewGuid(), breakMot, "mind", "desire_for_break", 2,
            StimulusIntensity.High, urgency: 0.50m, relevance: 0.40m, attraction: 0.80m, novelty: 0.40m));
        await Ok(life, AttentionCommands.Evaluate(Guid.NewGuid()));
        Assert.Equal(CandidateOutcome.SelectedForCognition, Assert.Single(att.Read(runtime.GetSnapshot()).LastEvaluation!.Selected).Outcome);
        await host.EnqueueAsync(Guid.NewGuid(), Guid.NewGuid(), "s-break",
            [CognitionTrigger.FromMotivation(breakMot, 2, StimulusIntensity.High)]);
        using (var t1 = await host.TryClaimNextAsync())
        {
            await t1!.CompleteAsync(new CognitionDecision(
                new IntentionId("int-work-on"), CognitionActionKind.ContinuePrevious, "keep_coding",
                RecordDismissFeedback: true, HabituationDelta: 0.10m, CooldownTicks: TimeSpan.FromMinutes(5).Ticks));
        }
        Assert.Equal(CandidateOutcome.SuppressedBySatisfaction,
            Assert.Single(att.PreviewEvaluate(runtime.GetSnapshot()).Evaluations).Outcome);

        // 3. T05：需求增强再次跨界 -> 原子转交刷手机 10 分钟
        await runtime.AdvanceToAsync(Origin.AddMinutes(40));
        var prodAt40 = runtime.GetSnapshot().FindOperation(codeOp)!.Progress!.Amount;
        await Ok(life, AttentionCommands.UpsertMotivation(Guid.NewGuid(), breakMot, "mind", "desire_for_break", 3,
            StimulusIntensity.Severe, urgency: 0.70m, relevance: 0.50m, attraction: 0.90m, novelty: 0.50m));
        await Ok(life, AttentionCommands.Evaluate(Guid.NewGuid()));
        var diagEval = att.Read(runtime.GetSnapshot()).LastEvaluation!;
        // 核对 §12.2 可解释诊断字段全部非空、数值自洽
        var diagCand = Assert.Single(diagEval.Evaluations);
        Assert.Equal(diagCand.Quality.EffectiveQuality - diagEval.Barrier.EffectiveBarrier - diagCand.SwitchCost, diagCand.Margin);
        Assert.True(diagEval.DerivedCapacities[LifeAttentionDimension.Executive] < 100);
        Assert.Equal(att.Profile.Version, diagEval.ProfileVersion);

        var resumeTrig = new IntentionId("after-phone");
        await host.EnqueueAsync(Guid.NewGuid(), Guid.NewGuid(), "s-break-2",
            [CognitionTrigger.FromMotivation(breakMot, 3, StimulusIntensity.Severe)]);
        using (var t2 = await host.TryClaimNextAsync())
        {
            await t2!.CompleteAsync(new CognitionDecision(
                new IntentionId("int-phone"), CognitionActionKind.SwitchActivity, "browse_phone",
                TargetActivity: phone, TargetDefinition: "phone", TargetMode: ExecutionMode.Foreground,
                Displacement: ActivityDisplacement.Suspend, Recovery: ResumePolicy.AutoResume,
                RecoveryTrigger: resumeTrig, RecoveryValidUntil: Origin.AddHours(2)));
        }

        // 4. A06：在岗摸鱼 10 分钟，在岗自然时间增加，暂停编程产出增量为 0
        await runtime.AdvanceToAsync(Origin.AddMinutes(50));
        Assert.Equal(prodAt40, runtime.GetSnapshot().FindOperation(codeOp)!.Progress!.Amount);

        // 5. A07（可选恢复成本：先以低效 Degraded 模式重入 2 分钟，再回到 Foreground，不倒推旧区间）+ T07 满足反馈
        await Ok(life, LifeActivityCommands.Complete(Guid.NewGuid(), phone));
        await Ok(life, LifeActivityCommands.Resume(Guid.NewGuid(), code, ExecutionMode.Degraded,
            automatic: true, trigger: resumeTrig, revision: runtime.GetSnapshot().Revision));
        await runtime.AdvanceToAsync(Origin.AddMinutes(52));
        var prodAfterRamp = runtime.GetSnapshot().FindOperation(codeOp)!.Progress!.Amount;
        // coding Foreground=2/tick, Degraded=1/tick -> 2 分钟按 1/tick 增量
        Assert.Equal(prodAt40 + TimeSpan.FromMinutes(2).Ticks, prodAfterRamp);

        await Ok(life, AttentionCommands.RecordFeedback(Guid.NewGuid(), breakKey, 3, StimulusIntensity.Severe,
            CandidateFeedbackKind.Satisfied, isInternal: true,
            cooldown: TimeSpan.FromMinutes(10), suppressDuration: TimeSpan.FromMinutes(30)));
        Assert.Equal(CandidateOutcome.SuppressedBySatisfaction,
            Assert.Single(att.PreviewEvaluate(runtime.GetSnapshot()).Evaluations).Outcome);
    }

    private static async Task<string> RunWorkdaySimulationAsync(int seed)
    {
        var rng = new Random(seed);
        Guid NextGuid()
        {
            var bytes = new byte[16];
            rng.NextBytes(bytes);
            return new Guid(bytes);
        }

        var sb = new StringBuilder();
        var facts = new List<string>();
        var factSync = new object();
        var (act, per, att, cog, runtime) = CreateStack(
            observer: f => { lock (factSync) facts.Add($"fact:{f.Revision}:{f.Topic}:{f.Payload?.GetRawText()}"); return ValueTask.CompletedTask; });
        var life = runtime.Bind(Life);
        var body = runtime.Bind(Body);
        var mail = runtime.Bind(Mail);
        using var host = new ScriptedCognitionHost(runtime, life, cog);

        var code = new ActivityId("code");
        var reply = new ActivityId("reply");
        await Ok(life, LifeActivityCommands.Initialize(NextGuid(), "office"));
        await Ok(life, LifeActivityCommands.Start(NextGuid(), code, "coding", ExecutionMode.Foreground));

        long baseRev = 0, mailRev = 0;
        for (var i = 1; i <= 4; i++)
        {
            await runtime.AdvanceToAsync(Origin.AddMinutes(i * 15));
            var f = Math.Round((decimal)(0.10 + rng.Next(0, 4) * 0.10), 2);
            await Ok(body, AttentionCommands.UpdateBaseline(NextGuid(), new(f, 0.30m, 0.30m, sourceRevision: ++baseRev)));
            var key = $"m_{i}";
            var mVer = ++mailRev;
            await Ok(mail, PerceptionCommands.Report(NextGuid(), StimulusKind.Notification, key, mVer,
                StimulusIntensity.High, "chat", expires: Origin.AddMinutes(i * 15 + 30)));
            await Ok(life, AttentionCommands.Evaluate(NextGuid()));
            var eval = att.Read(runtime.GetSnapshot()).LastEvaluation!;
            var c = eval.Evaluations.First(x => x.CandidateKey.EndsWith(":" + key, StringComparison.Ordinal));
            sb.AppendLine($"eval:{i}|rev={eval.SnapshotRevision}|B={eval.Barrier.EffectiveBarrier}|Q={c.Quality.EffectiveQuality}|D={c.Margin}|out={c.Outcome}");

            var stimId = PerceptionCommands.SignalId(Mail, StimulusKind.Notification, key);
            var reqId = NextGuid();
            await host.EnqueueAsync(NextGuid(), reqId, $"sess-{i}", [CognitionTrigger.FromStimulus(stimId, mVer, StimulusIntensity.High)]);
            using var turn = await host.TryClaimNextAsync(NextGuid());
            if (turn is null) continue;
            if (i == 2)
            {
                await Ok(mail, PerceptionCommands.Withdraw(NextGuid(), StimulusKind.Notification, key, ++mailRev));
                await turn.CompleteAsync(new CognitionDecision(new IntentionId($"int-{i}"),
                    CognitionActionKind.SwitchActivity, "reply_late",
                    TargetActivity: reply, TargetDefinition: "reply", TargetMode: ExecutionMode.Foreground));
            }
            else
            {
                await turn.CompleteAsync(new CognitionDecision(new IntentionId($"int-{i}"),
                    CognitionActionKind.ContinuePrevious, "stay_coding",
                    RecordDismissFeedback: true, HabituationDelta: 0.05m));
            }
            var last = cog.Read(runtime.GetSnapshot()).History.Last();
            sb.AppendLine($"turn:{i}|{last.Status}|{last.OutcomeCode}|fg={act.Read(runtime.GetSnapshot()).Foreground}");
        }

        host.Dispose();
        await runtime.DisposeAsync();
        lock (factSync)
            return sb + "---FACTS---" + Environment.NewLine + string.Join(Environment.NewLine, facts);
    }

    private static (LifeActivityModule Act, PerceptionModule Per, AttentionModule Att, CognitionModule Cog, RuntimeCoordinator Runtime)
        CreateStack(AttentionProfile? profile = null, CognitionOptions? cogOptions = null,
            int maxActive = 32, int obsHistory = 64, Func<RuntimeFact, ValueTask>? observer = null)
    {
        var act = new LifeActivityModule(Life, [
            new("coding", [
                new(ExecutionMode.Foreground, new(80, 65, 5, 55, 25, true), workPerTick: 2),
                new(ExecutionMode.Degraded, new(35, 30, 5, 20, 15, false), workPerTick: 1)
            ], workUnit: "loc"),
            new("drama", [new(ExecutionMode.Foreground, new(45, 75, 65, 45, 0, true), workPerTick: 1)], workUnit: "frame"),
            new("reply", [new(ExecutionMode.Foreground, new(55, 45, 0, 70, 25, true))]),
            new("phone", [new(ExecutionMode.Foreground, new(35, 60, 20, 20, 20, true))]),
            new("rest", [new(ExecutionMode.Foreground, new(10, 0, 0, 0, 0, true))]),
            new("speaker_call", [new(ExecutionMode.Foreground, new(40, 20, 40, 50, 10, true),
                physical: [new(Speaker, new("slot", 1))])]),
            new("player", [new(ExecutionMode.Background, new(0, 0, 0, 0, 0, false),
                physical: [new(Speaker, new("slot", 1))])], canPause: false)
        ], [new(Speaker, ResourceKind.Exclusive, new("slot", 1))]);

        var per = new PerceptionModule(Life, [
            new(Body, [StimulusKind.Persistent, StimulusKind.Transient], maxActive),
            new(Mail, [StimulusKind.Notification], maxActive),
            new(Calendar, [StimulusKind.Obligation], maxActive)
        ], obsHistory);

        StimulusScoringRule[] rules =
        [
            new(Mail, StimulusKind.Notification, "chat", baseUrgency: 0.50m, relevance: 0.60m, attraction: 0.70m, novelty: 0.60m),
            new(Calendar, StimulusKind.Obligation, "due", baseUrgency: 0.60m, relevance: 0.70m, attraction: 0.20m, novelty: 0.30m),
            new(Body, StimulusKind.Transient, "auditory", baseUrgency: 0.00m, relevance: 0.00m, attraction: 0.10m, novelty: 0.20m,
                decisionTier: NeedDecisionTier.PreAttentive)
        ];

        var att = new AttentionModule(Life, per, act, profile, rules, modifierSources: [Mood], bodyOwner: Body);
        var cog = new CognitionModule(act, per, att, cogOptions);
        var observers = observer is null ? null : new[] { observer };
        var runtime = new RuntimeCoordinator(Origin,
            [.. act.Commands, .. per.Commands, .. att.Commands, .. cog.Commands],
            new RuntimeBoundaryOptions(intervals: [act.Interval], observers: observers));
        return (act, per, att, cog, runtime);
    }

    private static async Task Ok(RuntimeClient client, RuntimeCommand cmd) =>
        Assert.Equal(RuntimeCommandStatus.Success, (await client.ExecuteAsync(cmd)).Status);
}
