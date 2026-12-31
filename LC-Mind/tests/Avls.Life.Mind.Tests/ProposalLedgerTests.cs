// ============================================================================
// 模块分层：Test / 提案分权验收（Avls.Life.Mind.Tests）
// 文件职责：通过公开账本契约验证来源隔离、材料依赖和合并后的结论投影。
// ============================================================================

using Avls.Life.Mind.Proposals;
using Avls.Life.Mind.Sdk;
using Xunit;

namespace Avls.Life.Mind.Tests;

/// <summary>独立测试命令、只读投影和正式求解之间的权限边界。</summary>
public sealed class ProposalLedgerTests
{
    /// <summary>更换编号、提高版本和调换证据顺序均不能刷新同一答案，也不能探知是否已经求解。</summary>
    [Fact]
    public void EquivalentEvidenceCannotRenewAnAnswer()
    {
        var ledger = Create();
        var ready = ledger.Material(Prepared(ledger), "facts", new("events", 4, "estimate", 2, "60", 900), 0).State;
        var proposal = New() with { Evidence = [new("goal_due", 8), new("estimate", 2)] };
        var pending = ledger.Propose(ready, "one", proposal, 0).State;
        var done = ledger.Complete(pending, Assert.IsType<ProposalWork>(ledger.Next(pending, 1)), "ok", 1, 10);
        var same = proposal with { Evidence = [..proposal.Evidence.Reverse()], ExpiresAt = 1200 };
        foreach (var state in new[] { pending, done })
        {
            Assert.Equal("Invalid", ledger.Update(state, "one", same with { Version = 2 }, 2).Ack.Status);
            Assert.Equal("Invalid", ledger.Propose(state, "one", same with { ProposalNo = 42 }, 2).Ack.Status);
        }
        Assert.Equal("Hidden", ledger.Result(done, "result", new("report", 41, 1), 10).Status);
    }

    private static ProposalChannel Writer(string source, string scope = "team") =>
        new(source, "due", 3, "report", "R17", scope, ["propose", "update", "withdraw", "suggest"],
            [new("deadline_fit", "feasibility", ["goal_due"], ["estimate"]),
             .. Enumerable.Range(2, 4).Select(i => new ProposalRule($"fit{i}", "feasibility", ["goal_due"]))], []);

    private static ProposalChannel Owner() =>
        new("facts", "events", 4, "report", "R17", "team", ["material", "invalidate"], [],
            [new("goal_due", ["check"], ["result", "observer"]), new("estimate", ["check"], ["result"])]);

    private static ProposalLedger Create() => new([Writer("one"), Writer("two"), Owner()], [
        new("status", "report", "one", "due", "problem_status"),
        new("result", "report", "one", "due", "problem_result", ["ok"]),
        new("observer", "report", "one", "due", "problem_result", ["ok"]),
        new("observer", "window", "facts", "events", "context", MaterialAlias: "goal_due"),
        new("result", "other", "two", "due", "problem_result", ["ok"])
    ]);

    private static Proposal New(long number = 41, long version = 1) =>
        new("due", 3, number, version, "report", "R17", "deadline_fit", [new("goal_due", 8)], 1000);

    private static ProposalState Prepared(ProposalLedger ledger) =>
        ledger.Material(ProposalState.Empty, "facts", new("events", 4, "goal_due", 8, "18:00", 900), 0).State;

    /// <summary>写回执仅确认本次登记，状态读者和结论读者按各自的别名与授权独立查阅。</summary>
    [Fact]
    public void IndependentGrantsDoNotImplyEachOther()
    {
        var ledger = Create();
        var original = Prepared(ledger);
        var key = new ReadKey("report", 41, 1);
        Assert.Equal("Denied", ledger.Propose(original, "status", New(), 0).Ack.Status);
        var (state, ack) = ledger.Propose(original, "one", New(), 0);
        Assert.Equal(new WriteAck(41, 1, "Recorded"), ack);
        Assert.Equal("Pending", ledger.Status(state, "status", key, 0).Status);
        Assert.Equal("Hidden", ledger.Status(state, "one", key, 0).Status);
        Assert.Equal("Hidden", ledger.Status(state, "result", key, 0).Status);
        var work = Assert.IsType<ProposalWork>(ledger.Next(state, 10));
        Assert.Equal("18:00", Assert.Single(work.Inputs).Value);
        state = ledger.Complete(state, work, "ok", 10, 100);
        Assert.Equal("Closed", ledger.Status(state, "status", key, 10).Status);
        Assert.Equal("Hidden", ledger.Result(state, "status", key, 10).Status);
        Assert.Equal("Hidden", ledger.Result(state, "one", key, 10).Status);
        Assert.Equal(new ResultView("View", "ok", 1, 100), ledger.Result(state, "result", key, 10));
        Assert.Equal("Hidden", ledger.Result(state, "result", key, 100).Status);
        Assert.Null(ledger.Next(state, 101));
    }

    /// <summary>同时空的两个角色可能拥有相同编号，不能拿一个角色的工作回填另一个角色的账本。</summary>
    [Fact]
    public void WorkCannotBeCompletedInAnotherActorWithMatchingVersions()
    {
        var ledger = Create();
        var first = ledger.Propose(Prepared(ledger), "one", New(), 0).State;
        var otherFacts = ledger.Material(ProposalState.Empty, "facts",
            new("events", 4, "goal_due", 8, "21:00", 900), 0).State;
        var other = ledger.Propose(otherFacts, "one", New(), 0).State;
        var work = Assert.IsType<ProposalWork>(ledger.Next(first, 1));
        Assert.Same(other, ledger.Complete(other, work, "ok", 2, 400));
        Assert.Equal("21:00", Assert.Single(Assert.IsType<ProposalWork>(ledger.Next(other, 2)).Inputs).Value);
    }

    /// <summary>两个来源同号同题只求解一次，收回一方立即封存旧判断并为剩余依赖重新判断。</summary>
    [Fact]
    public void MergedSourcesRemainIndependentAndDisclosureUsesAllInputs()
    {
        var ledger = Create();
        var state = ledger.Material(Prepared(ledger), "facts", new("events", 4, "estimate", 2, "60", 800), 0).State;
        var first = New();
        state = ledger.Propose(state, "one", first, 0).State;
        var second = first with { Evidence = [new("goal_due", 8), new("estimate", 2)] };
        state = ledger.Propose(state, "two", second, 0).State;
        Assert.Equal(1, ledger.Pending(state, 1));
        var both = Assert.IsType<ProposalWork>(ledger.Next(state, 1));
        Assert.Equal(2, both.Inputs.Length);
        Assert.Equal(800, both.ExpiresAt);
        state = ledger.Complete(state, both, "ok", 2, 1200);
        var key = new ReadKey("report", 41, 1);
        Assert.Equal("Hidden", ledger.Result(state, "observer", key, 2).Status);
        Assert.Equal("View", ledger.Result(state, "result", key, 2).Status);
        Assert.Equal(800, ledger.Result(state, "result", key, 2).ExpiresAt);
        var withdrawal = new Withdrawal("due", 3, 41, 2);
        Assert.Equal("Denied", ledger.Withdraw(state, "result", withdrawal, 3).Ack.Status);
        state = ledger.Withdraw(state, "two", withdrawal, 3).State;
        Assert.Equal("Hidden", ledger.Result(state, "result", key, 3).Status);
        Assert.Same(state, ledger.Withdraw(state, "two", withdrawal, 4).State);
        Assert.Equal("Stale", ledger.Propose(state, "two", second, 4).Ack.Status);
        var remaining = Assert.IsType<ProposalWork>(ledger.Next(state, 4));
        Assert.Single(remaining.Inputs);
        state = ledger.Complete(state, remaining, "ok", 5, 500);
        Assert.Equal("View", ledger.Result(state, "observer", key, 5).Status);
        Assert.Equal("Hidden", ledger.Result(state, "result", key with { Alias = "other" }, 5).Status);
        state = ledger.Withdraw(state, "one", withdrawal, 6).State;
        Assert.Null(ledger.Next(state, 6));
        Assert.Equal("Closed", ledger.Status(state, "status", key, 6).Status);
    }

    /// <summary>提示只参与同优先级内的有限裁决，重试、跳号或新提案修订不能误用旧提示。</summary>
    [Fact]
    public void DuplicatesGapsAndHintsDoNotCauseExtraWork()
    {
        var ledger = Create();
        var original = New();
        var state = ledger.Propose(Prepared(ledger), "one", original, 0).State;
        var replay = ledger.Propose(state, "one", New(), 1);
        Assert.Same(state, replay.State);
        Assert.Equal("Recorded", replay.Ack.Status);
        Assert.Equal("Conflict", ledger.Propose(state, "one", New() with { ExpiresAt = 1200 }, 1).Ack.Status);
        Assert.Equal("Gap", ledger.Update(state, "one", New(version: 3), 1).Ack.Status);
        Assert.Equal("Denied", ledger.Update(state, "one", New(version: 2) with { Epoch = 2 }, 1).Ack.Status);
        Assert.Equal("Denied", ledger.Update(state, "one", New(version: 2) with { Instance = "R18" }, 1).Ack.Status);
        var work = Assert.IsType<ProposalWork>(ledger.Next(state, 2));
        state = ledger.Complete(state, work, "unlisted", 3, 100);
        Assert.Equal("Hidden", ledger.Result(state, "result", new("report", 41, 1), 3).Status);
        var hint = new Suggestion("due", 3, 41, 1, 1, 1, 100);
        Assert.Equal("Invalid", ledger.Suggest(state, "one", hint with { Urgency = 101 }, 3).Ack.Status);
        state = ledger.Suggest(state, "one", hint, 3).State;
        Assert.Same(state, ledger.Suggest(state, "one", hint, 4).State);
        Assert.Equal("Conflict", ledger.Suggest(state, "one", hint with { Importance = 50 }, 4).Ack.Status);
        Assert.Null(ledger.Next(state, 4));
        state = ledger.Material(state, "facts", new("events", 4, "goal_due", 9, "19:00", 900), 5).State;
        state = ledger.Update(state, "one", New(version: 2) with { Evidence = [new("goal_due", 9)] }, 5).State;
        Assert.Equal("Stale", ledger.Suggest(state, "one", hint, 6).Ack.Status);
        Assert.Equal("Recorded", ledger.Suggest(state, "one", hint with { Version = 2 }, 6).Ack.Status);
    }

    /// <summary>材料拥有者推高水位后，旧答案与未提交工作都不可用，只有新引用可恢复求解。</summary>
    [Fact]
    public void MaterialInvalidationRevokesExactDependenciesIncludingPendingReplies()
    {
        var ledger = Create();
        var state = ledger.Propose(Prepared(ledger), "one", New(), 0).State;
        var work = Assert.IsType<ProposalWork>(ledger.Next(state, 1));
        var request = new Invalidation("events", 4, "goal_due", 8);
        Assert.Equal("Denied", ledger.Invalidate(state, "one", request, 1).Ack.Status);
        var invalid = ledger.Invalidate(state, "facts", request, 2).State;
        Assert.Same(invalid, ledger.Complete(invalid, work, "ok", 3, 500));
        Assert.Null(ledger.Next(invalid, 3));
        var due = new Material("events", 4, "goal_due", 8, "19:00", 1000);
        Assert.Equal("Stale", ledger.Material(invalid, "facts", due, 3).Ack.Status);
        var done = ledger.Complete(state, work, "ok", 1, 500);
        var key = new ReadKey("report", 41, 1);
        Assert.Equal("View", ledger.Result(done, "result", key, 1).Status);
        done = ledger.Material(done, "facts", due with { Revision = 9 }, 4).State;
        Assert.Equal("Hidden", ledger.Result(done, "result", key, 4).Status);
        Assert.Null(ledger.Next(done, 4));
        var revised = New(version: 2) with { Evidence = [new("goal_due", 9)] };
        done = ledger.Update(done, "one", revised, 5).State;
        Assert.Equal("19:00", Assert.Single(Assert.IsType<ProposalWork>(ledger.Next(done, 5)).Inputs).Value);
        Assert.Equal(new ContextView("View", "19:00", 1000), ledger.Context(done, "observer", new("window", "R17"), 5));
        Assert.Equal("Hidden", ledger.Context(done, "observer", new("window", "R18"), 5).Status);
        Assert.Equal("Hidden", ledger.Context(done, "result", new("window", "R17"), 5).Status);
        done = ledger.Disable(done, "facts", 6);
        Assert.Equal("Hidden", ledger.Context(done, "observer", new("window", "R17"), 6).Status);
        Assert.Null(ledger.Next(done, 6));
        Assert.Equal("Denied", ledger.Material(done, "facts", due with { Revision = 10 }, 7).Ack.Status);
    }

    /// <summary>满额时不消耗下一编号，撤回腾出槽位后按同一内容重试成功。</summary>
    [Fact]
    public void SaturationDoesNotBlockWithdrawalOrConsumeTheNewNumber()
    {
        var ledger = Create();
        var state = Prepared(ledger);
        for (int i = 1; i <= 4; i++)
            state = ledger.Propose(state, "one", New(i) with { Question = i == 1 ? "deadline_fit" : $"fit{i}" }, 0).State;
        var extra = New(5) with { Question = "fit5" };
        var busy = ledger.Propose(state, "one", extra, 1);
        Assert.Equal("Busy", busy.Ack.Status);
        Assert.Same(state, busy.State);
        state = ledger.Withdraw(state, "one", new("due", 3, 1, 2), 2).State;
        Assert.Equal("Recorded", ledger.Propose(state, "one", extra, 3).Ack.Status);
        Assert.Equal("Stale", ledger.Propose(state, "one", New(1), 3).Ack.Status);
    }

    /// <summary>所有支持槽、材料槽和撤回水位同时占满时，完整状态仍能一次编码进框架的 64 KiB 槽。</summary>
    [Fact]
    public void MaximumStateFitsOneFrameworkSlotAndRoundTrips()
    {
        static string Label(char prefix, int i) => prefix + i.ToString("D63", System.Globalization.CultureInfo.InvariantCulture);
        var aliases = Enumerable.Range(0, 16).Select(i => Label('a', i)).ToArray();
        var channels = aliases.Select((alias, i) => new ProposalChannel(Label('p', i), Label('c', i), long.MaxValue,
            Label('s', 0), Label('i', 0), Label('d', 0), ["propose", "withdraw", "material", "suggest"],
            [new(Label('q', i), Label('t', i), aliases[..4])], [new(alias, ["check"], ["result"])])).ToArray();
        var ledger = new ProposalLedger(channels, []);
        var state = ProposalState.Empty;
        const long max = long.MaxValue;
        foreach (var c in channels)
            state = ledger.Material(state, c.Source, new(c.Channel, max, c.Materials[0].Alias, max,
                new string('情', 128), max), 0).State;
        foreach (var c in channels)
        {
            var item = new Proposal(c.Channel, max, max - 1, 1, c.Subject, c.Instance, c.Rules[0].Question,
                aliases.Take(4).Select(k => new EvidenceRef(k, max)).ToArray(), max);
            state = ledger.Propose(state, c.Source, item, 0).State;
            state = ledger.Withdraw(state, c.Source, new(c.Channel, max, max - 1, 2), 1).State;
            state = ledger.Propose(state, c.Source, item with { ProposalNo = max }, 2).State;
            state = ledger.Suggest(state, c.Source, new(c.Channel, max, max, 1, 1, 100, 100), 2).State;
        }
        Assert.Equal(16, ledger.Pending(state, 2));
        for (var i = 0; i < 16; i++)
            state = ledger.Complete(state, Assert.IsType<ProposalWork>(ledger.Next(state, 2)),
                new string('报', 64), 2, max);
        var encoded = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(state);
        Assert.InRange(encoded.Length, 1, 65536);
        var restored = System.Text.Json.JsonSerializer.Deserialize<ProposalState>(encoded);
        Assert.NotNull(restored);
        Assert.Null(ledger.Next(restored, 3));
    }

    /// <summary>一次计算同时返回待办量和必要复核，材料撤销或成员到期后不使用旧摘要。</summary>
    [Fact]
    public void ScheduleUsesTheCurrentSnapshotAndItsLiveMembers()
    {
        var ledger = Create();
        var state = ledger.Propose(Prepared(ledger), "one", New() with { ExpiresAt = 50 }, 0).State;
        state = ledger.Propose(state, "two", New(), 0).State;
        Assert.Equal((1, (long?)null), ledger.Schedule(state, 0));
        var work = Assert.IsType<ProposalWork>(ledger.Next(state, 1));
        var done = ledger.Complete(state, work, "ok", 2, 500);
        Assert.Equal((0, (long?)50), ledger.Schedule(done, 2));
        Assert.Equal((1, (long?)null), ledger.Schedule(done, 50));
        var revoked = ledger.Disable(done, "facts", 3);
        Assert.Equal((0, (long?)null), ledger.Schedule(revoked, 3));
        Assert.Equal((1, (long?)null), ledger.Schedule(state, 3));
    }

    /// <summary>只在合并来源分批到期时要求重新检查，许可材料只能指向刚刚完成的有效支持。</summary>
    [Fact]
    public void PartialExpiryInvalidatesTheOldWitnessAndSchedulesOneReview()
    {
        var ledger = Create();
        var state = ledger.Propose(Prepared(ledger), "one", New() with { ExpiresAt = 50 }, 0).State;
        state = ledger.Propose(state, "two", New(), 0).State;
        Assert.Null(ledger.NextReview(state, 0));
        var work = Assert.IsType<ProposalWork>(ledger.Next(state, 1));
        Assert.Null(ledger.Witness(state, work, "two", "due", "other", 1));
        state = ledger.Complete(state, work, "ok", 2, 500);
        var key = new ReadKey("other", 41, 1);
        Assert.Equal(key, ledger.Witness(state, work, "two", "due", "other", 2));
        Assert.Null(ledger.Witness(state, work, "other", "due", "other", 2));
        Assert.Equal(50, ledger.NextReview(state, 2));
        Assert.Null(ledger.Witness(state, work, "one", "due", "report", 50));
        Assert.Equal("Hidden", ledger.Result(state, "result", key, 50).Status);
        var next = Assert.IsType<ProposalWork>(ledger.Next(state, 50));
        state = ledger.Complete(state, next, "ok", 50, 300);
        Assert.Null(ledger.NextReview(state, 50));
        Assert.Null(ledger.Witness(state, work, "two", "due", "other", 50));
        Assert.Null(ledger.Witness(state, next, "one", "due", "report", 50));
        Assert.Equal(key, ledger.Witness(state, next, "two", "due", "other", 50));
        Assert.Equal(new ResultView("View", "ok", 2, 300), ledger.Result(state, "result", key, 50));
    }

    /// <summary>同一主体兼有读写时可单独停用一侧。停写保留在途支持，停读必须遮蔽所有原有投影。</summary>
    [Fact]
    public void DirectionalRevocationPreservesExistingSupportWithoutConferringOtherRights()
    {
        var owner = Owner();
        owner.Materials[0] = owner.Materials[0] with { Audiences = ["one", "other"] };
        var ledger = new ProposalLedger([Writer("one"), owner], [
            new("one", "answer", "one", "due", "problem_result", ["ok"]),
            new("one", "stage", "one", "due", "problem_status"),
            new("one", "due_at", "facts", "events", "context", MaterialAlias: "goal_due"),
            new("other", "answer", "one", "due", "problem_result", ["ok"])
        ]);
        var submitted = ledger.Propose(Prepared(ledger), "one", New(), 0).State;
        var closed = ledger.Disable(submitted, "one", 1, "write");
        Assert.Same(closed, ledger.Disable(closed, "one", 1, "write"));
        Assert.Equal("Denied", ledger.Propose(closed, "one", New(), 1).Ack.Status);
        Assert.Equal("Denied", ledger.Update(closed, "one", New(version: 2), 1).Ack.Status);
        Assert.Equal("Denied", ledger.Withdraw(closed, "one", new("due", 3, 41, 2), 1).Ack.Status);
        var work = Assert.IsType<ProposalWork>(ledger.Next(closed, 1));
        var solved = ledger.Complete(closed, work, "ok", 2, 100);
        var key = new ReadKey("answer", 41, 1);
        Assert.Equal("View", ledger.Result(solved, "one", key, 2).Status);
        var hidden = ledger.Disable(solved, "one", 3, "read");
        Assert.Equal("Hidden", ledger.Result(hidden, "one", key, 3).Status);
        Assert.Equal("Hidden", ledger.Status(hidden, "one", key with { Alias = "stage" }, 3).Status);
        Assert.Equal("Hidden", ledger.Context(hidden, "one", new("due_at", "R17"), 3).Status);
        Assert.Equal("View", ledger.Result(hidden, "other", key, 3).Status);
        var revoked = ledger.Disable(hidden, "one", 4, "all");
        Assert.Equal("Hidden", ledger.Result(revoked, "other", key, 4).Status);
        var readClosed = ledger.Disable(submitted, "one", 1, "read");
        readClosed = ledger.Material(readClosed, "facts", new("events", 4, "goal_due", 9, "19:00", 900), 2).State;
        var update = New(version: 2) with { Evidence = [new("goal_due", 9)] };
        Assert.Equal("Recorded", ledger.Update(readClosed, "one", update, 2).Ack.Status);
        Assert.Same(submitted, ledger.Disable(submitted, "one", 1, "unrecognized"));
    }

    /// <summary>两名来源共同支持同一题时，按本轮实际选中的来源推进游标，第三名不能被连续更正挤掉。</summary>
    [Fact]
    public void RepeatedEditsToASharedQuestionCannotStarveAnotherSource()
    {
        var third = Writer("three") with { Rules = [new("start_fit", "start", ["goal_due"])] };
        var ledger = new ProposalLedger([Writer("one"), Writer("two"), third, Owner()], []);
        var state = ledger.Propose(Prepared(ledger), "one", New(), 0).State;
        state = ledger.Propose(state, "two", New(), 0).State;
        state = ledger.Propose(state, "three", New() with { Question = "start_fit" }, 0).State;
        for (var version = 2; version <= 3; version++)
        {
            var shared = Assert.IsType<ProposalWork>(ledger.Next(state, version));
            Assert.Equal("deadline_fit", shared.Question);
            state = ledger.Complete(state, shared, "ok", version, 800);
            state = ledger.Material(state, "facts", new("events", 4, "estimate", version,
                (60 + version).ToString(), 900), version).State;
            var revision = New(version: version) with
            {
                Evidence = [new("goal_due", 8), new("estimate", version)], ExpiresAt = 900 - version
            };
            state = ledger.Update(state, "two", revision, version).State;
        }
        Assert.Equal("start_fit", Assert.IsType<ProposalWork>(ledger.Next(state, 4)).Question);
    }
}
