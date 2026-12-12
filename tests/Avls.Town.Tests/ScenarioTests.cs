// ============================================================================
// 模块分层：Test - 街区配置与组合边界（Avls.Town.Tests）
// 文件职责：覆盖非法开局、合法大载荷、同刻身体预测，以及不依赖特定剧情或规划器的行为组合。
// ============================================================================

using Avls.Decisions;
using Avls.LifeModel;
using Avls.WorldCore;

namespace Avls.Town.Tests;

/// <summary>验证受支持的初态范围及与默认剧本无关的实际尝试。</summary>
public sealed class ScenarioTests
{
    /// <summary>不合法的身份、字段、价格和数量必须在模拟开始前被拒绝。</summary>
    [Fact]
    public async Task InvalidSetupsCannotStart()
    {
        var scene = Scenario.Office();
        var lin = scene.People[0];
        var item = scene.District.Catalog[0];
        Scenario[] invalid = [
            scene with { People = [] }, scene with { People = [lin, lin] },
            scene.Change(p => p with { Id = "audit" }), scene.Change(p => p with { Packing = ["unknown"] }),
            scene.Change(p => p with { Cash = -1 }), scene.Change(p => p with { Growth = 601 }),
            scene.Change(p => p with { History = [new("sleep", "断行\n不属于单条记忆")] }),
            scene with { District = new([item, item]) },
            scene with { District = new([item with { Use = (Use)123 }]) },
            scene with { District = new([item with { Price = 0 }]) },
            scene with { District = new([item with { Stock = 20 }, item with { Kind = "coat", Stock = 20 }]) },
            scene with { StartMinute = 1440 }
        ];
        foreach (var bad in invalid) await Assert.ThrowsAsync<ArgumentException>(() => TownSession.StartAsync(bad));
    }

    /// <summary>构造两人、满货架、满背包、长中文名称。框架契约应容纳实际场景和主体可用的整个动作目录。</summary>
    [Fact]
    public async Task FullCatalogStillFitsTheFramework()
    {
        var basis = Scenario.Colleagues();
        var catalog = Enumerable.Range(0, 8).Select(i =>
            new ItemType($"measuringtool{i}", new string('测', 17) + i, Use.Measure, 2, 1, 4, 10000)).ToArray();
        var people = basis.People.Select(p => p with
        {
            Packing = catalog.Select(t => t.Kind).ToArray(), BagSize = 8,
            History = Enumerable.Range(0, 4).Select(i => new Backstory($"story{i}", new string('忆', 96))).ToArray()
        }).ToArray();
        var scene = basis with { District = new(catalog, Visibility: 10000), People = people };
        await using var town = await TownSession.StartAsync(scene);
        foreach (var type in catalog) await town.Do(new("search", type.Kind, "cabinet"));
        var view = Assert.IsType<Perspective>(town.Observe("lin"));
        Assert.Equal(16, view.Scene.Items.Length);
        Assert.Equal(56, town.World().Items.Count);
        Assert.Equal(8, view.Offers.Count(o => o.Act.Verb == "ask"));
        Assert.Equal(view.Offers.Length, view.Offers.DistinctBy(o => o.Act).Count());
        Assert.Contains("行动清单", PromptComposer.Compose(view).User);
        await using var replay = await town.Record().ReplayAsync();
        Assert.Equal(56, replay.World().Items.Count);
    }

    /// <summary>两人的病程、水分、饥饿和睡意同刻达到首个阈值。提前一刻观察不应改变最终结果。</summary>
    [Fact]
    public async Task SimultaneousPredictionsAreDrainedExactlyOnce()
    {
        var basis = Scenario.Colleagues();
        var scene = basis with { People = basis.People.Select(p => p with
            { Growth = 60, Water = 20, Hunger = 20, Drowsiness = 20 }).ToArray() };
        var due = Exercise.At(9, 20);
        await using var town = await TownSession.StartAsync(scene);
        await town.RunUntilAsync(due - TimeSpan.FromTicks(1));
        Assert.Empty(town.Events);
        await town.RunUntilAsync(due);
        var digest = town.Record().Digest;
        await town.RunUntilAsync(due);
        Assert.Equal(digest, town.Record().Digest);
        foreach (var actor in scene.People.Select(p => p.Id))
        {
            var before = Assert.IsType<Perspective>(town.Observe(actor));
            Assert.Equal(["dry", "hungry", "tired"], before.Needs.Select(n => n.Signal.Kind));
            Assert.Equal(20, town.Course(actor).Band);
            Assert.All(before.Needs, n => Assert.Equal(due.Ticks, n.At));
        }
        await using var whole = await TownSession.StartAsync(scene);
        await whole.RunUntilAsync(due);
        Assert.Equal(digest, whole.Record().Digest);
    }

    // 抽样索引只依赖人物和轮次。从本人本轮机会中任选，故意不遵守默认策略的目标排序。
    private sealed class Explorer(int seed) : IPolicy
    {
        /// <summary>从真实目录选择一项合法尝试，不预设成功或固定动词。</summary>
        /// <param name="view">当事人收到的机会。</param>
        /// <param name="cancellationToken">应用停止时中止提交。</param>
        /// <returns>可追溯种子与选择时刻的实验提案。</returns>
        public ValueTask<Proposal> ChooseAsync(Perspective view, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sample = Sampling.Draw(seed, view.Actor, view.Turn);
            var offer = view.Offers[sample * view.Offers.Length / 10000];
            return ValueTask.FromResult(new Proposal(new(offer.Act), "explorer"));
        }
    }

    /// <summary>不同开局和任意合法行动组合下，核查交易守恒、审计连接、个人轮次及重放。</summary>
    /// <param name="seed">角色选择与世界的种子。</param>
    /// <param name="growth">含零、快慢病程和不能整除逻辑刻度的增长速率。</param>
    [Theory]
    [InlineData(-47, 0)]
    [InlineData(23, 73)]
    [InlineData(105, 600)]
    public async Task UnscriptedChoicesRemainReplayable(int seed, int growth)
    {
        var scene = Scenario.Colleagues(seed).Change(p => p with { Growth = growth, Water = 3, Debt = 22 });
        await using var town = await TownSession.StartAsync(scene);
        await town.RunUntilAsync(town.Now + TimeSpan.FromHours(4), new Explorer(seed));
        Assert.All(town.Frames, f => Assert.Single(f.View.Offers, o => o.Act == f.Proposal.Intent.Act));
        Assert.All(town.Events, e => Assert.All(e.Fact.Parents, id => Assert.InRange(id, 1, e.Id - 1)));
        Assert.Equal(scene.Payroll + scene.People.Sum(p => p.Cash), town.Accounts().Accounts.Sum(a => a.Cents));
        var r = town.Record();
        await using var replay = await r.ReplayAsync();
        Assert.Equal(r.Digest, replay.Record().Digest);
    }
}
