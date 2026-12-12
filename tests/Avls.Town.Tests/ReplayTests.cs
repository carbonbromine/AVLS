// ============================================================================
// 模块分层：Test - 复现实验（Avls.Town.Tests）
// 文件职责：用真实多插件装配检验任意分段、跨进程存档、错误输入检测、长期预算和可变数组边界。
// ============================================================================

using System.Text.Json;
using Avls.Decisions;
using Avls.LifeModel;

namespace Avls.Town.Tests;

/// <summary>核查跨角色、跨时间和跨会话的一致性，保持每个内核唯一驱动。</summary>
public sealed class ReplayTests
{
    /// <summary>在干燥阈值两侧和同刻活动处截断。外部推进粒度不得改变日志、记忆或未来的随机结果。</summary>
    [Fact]
    public async Task SplitRunsAndOfflineReplayAgree()
    {
        var scenario = Scenario.Colleagues();
        var planner = new Planner();
        var end = Exercise.At(11, 18);
        var threshold = new TimeSpan(9, 48, 20);
        await using var whole = await TownSession.StartAsync(scenario);
        await whole.RunUntilAsync(end, planner);
        await using var split = await TownSession.StartAsync(scenario);
        foreach (var t in new[] { Exercise.At(9, 3), Exercise.At(9, 46), threshold - TimeSpan.FromTicks(1),
                     threshold, threshold + TimeSpan.FromTicks(1), Exercise.At(9, 54), Exercise.At(10, 1), Exercise.At(10, 18) })
            await split.RunUntilAsync(t, planner);
        Assert.Contains(split.World().People, p => p.Place == "road");
        var record = split.Record();
        var json = JsonSerializer.Serialize(record, Recording.Json());
        var restored = Assert.IsType<Recording>(JsonSerializer.Deserialize<Recording>(json, Recording.Json()));
        await using var replay = await restored.ReplayAsync();
        Assert.Equal(record.Digest, replay.Record().Digest);
        await replay.RunUntilAsync(end, planner);
        await split.RunUntilAsync(end, planner);
        Assert.Equal(whole.Record().Digest, split.Record().Digest);
        Assert.Equal(whole.Record().Digest, replay.Record().Digest);
        Assert.Equal(whole.Pending, replay.Pending);
    }

    /// <summary>更改已提交的想法、次序或版本都无法冒充原记录。取消不能被误判为读档成功。</summary>
    [Fact]
    public async Task InvalidReplaysFailClosed()
    {
        await using var town = await TownSession.StartAsync(Scenario.Office());
        await town.Do(new("wait"));
        var r = town.Record();
        var input = Assert.Single(r.Inputs);
        var modified = input with { Proposal = new(new(new("wait"), "这句话是后来添加的。")) };
        foreach (var bad in new[] { r with { Version = -1 }, r with { Until = 0 },
                     r with { Inputs = [modified] }, r with { Inputs = [input, input] }, r with { Digest = "other" } })
            await Assert.ThrowsAsync<InvalidDataException>(() => bad.ReplayAsync());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => r.ReplayAsync(ct: new CancellationToken(true)));
    }

    /// <summary>在同刻的第二个决定前更改主意。保留第一人的在途活动，也不导入第二人的未来经历。</summary>
    [Fact]
    public async Task ForkKeepsOnlyTheCommittedPrefix()
    {
        await using var original = await TownSession.StartAsync(Scenario.Colleagues());
        await original.RunUntilAsync(Exercise.At(9, 12), new Planner());
        var archive = original.Record();
        await using var fork = await archive.ReplayBeforeAsync(2);
        Assert.Equal(Exercise.At(9, 0), fork.Now);
        Assert.Equal("lin", Assert.Single(fork.Frames).View.Actor);
        Assert.Equal("work", fork.Status("lin").Act?.Verb);
        Assert.Equal(0, fork.Job("zhou").Entered);
        Assert.Empty(fork.Memories("zhou"));
        Assert.Equal(PromptComposer.Compose(original.Frames[1].View), PromptComposer.Compose(fork.Observe("zhou")!));
        await fork.Do(new("move", "park"), "zhou");
        await fork.RunUntilAsync(original.Now);
        Assert.Equal(2, original.Job("zhou").Checked);
        Assert.Equal(0, fork.Job("zhou").Checked);
        Assert.NotEqual(archive.Digest, fork.Record().Digest);
        Assert.Equal(archive.Digest, original.Record().Digest);
        await using var replay = await fork.Record().ReplayAsync();
        Assert.Equal("park", replay.Observe("zhou")!.Scene.Place);
        await Assert.ThrowsAsync<InvalidDataException>(() => (archive with { Digest = "bad" }).ReplayBeforeAsync(1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => archive.ReplayBeforeAsync(0));
    }

    /// <summary>装配后更改初态、可见投影、回放对象和因果数组，不得篡改已经发生的事实。</summary>
    [Fact]
    public async Task InspectionDoesNotMutateRecordedFacts()
    {
        var scenario = Scenario.Office();
        await using var town = await TownSession.StartAsync(scenario);
        await town.RunUntilAsync(Exercise.At(9, 55), new Planner());
        var r = town.Record();
        scenario.People[0].Packing[0] = "book";
        r.Scenario.People[0].History[0] = new("other", "一段不相干的往事");
        town.World().Items.Clear();
        town.Frames[0].View.Scene.Map[0].Services[0] = new("unknown");
        town.Frames[0].View.Offers[0] = new(new("hack"), "无法执行", 1, "unknown");
        town.Frames[^1].View.Memories.First(m => m.Sources.Length > 0).Sources[0] = 1000;
        town.Events.First(e => e.Fact.Parents.Length > 0).Fact.Parents[0] = -1;
        var chain = town.Explain(town.Status("lin").Wake);
        chain[^1].Fact.Parents[0] = -1;
        Assert.Equal(r.Digest, town.Record().Digest);
        Assert.DoesNotContain(town.Events, e => e.Fact.Parents.Contains(-1));
    }

    /// <summary>不依赖当天剧情。多次睡醒以后，个人记忆及账本窗口有界，工资、物品、累计进度和作品仍在。</summary>
    [Fact]
    public async Task SeveralDaysKeepInvariants()
    {
        var scenario = Scenario.Colleagues(21);
        await using var town = await TownSession.StartAsync(scenario);
        await town.RunUntilAsync(town.Now + TimeSpan.FromDays(3), new Planner());
        var ledger = town.Accounts();
        Assert.InRange(ledger.Recent.Length, 1, 32);
        Assert.Equal(scenario.Payroll + scenario.People.Sum(p => p.Cash), ledger.Accounts.Sum(a => a.Cents));
        Assert.True(town.World().Items.Select(i => i.Id).Distinct().Count() == town.World().Items.Count);
        var events = town.Events;
        foreach (var person in scenario.People)
        {
            Assert.InRange(town.Memories(person.Id).Length, 1, 40);
            Assert.True(town.Job(person.Id).Checked >= person.Rows);
            Assert.NotEmpty(town.Notebook(person.Id).Species);
            Assert.Contains(events, e => e.Fact.Actor == person.Id && e.Fact.Kind == "page");
            Assert.InRange(town.Personality(person.Id).WaterHabit, 60, 100);
        }
        Assert.All(events, e => Assert.All(e.Fact.Parents, n => Assert.InRange(n, 1, e.Id - 1)));
        Assert.InRange(town.Pending, 0, scenario.People.Length);
    }
}
