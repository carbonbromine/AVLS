// ============================================================================
// 模块分层：Test / Mind 验收（Avls.Life.Mind.Tests）
// 文件职责：用 xUnit 按编号发现 S、R、T、A、F、K、O 七组反例，确保控制台和测试宿主执行同一套断言。
// ============================================================================

using IntegrationTests;
using Xunit;

namespace Avls.Life.Mind.Tests;

/// <summary>在一个测试类的生命周期内收集本轮运行结果，独立核对约定的七组编号。</summary>
/// <remarks>
/// 夹具只共享已经完成的断言值。每次初始化都重新创建运行实例，不从磁盘报告加载任何判定。
/// 控制台的计时和文件发布不参与单元测试，也不会修改待核对的原始轨迹。
/// </remarks>
public sealed class AcceptanceRun : IAsyncLifetime
{
    // 清单独立于实际回调，避免漏掉的断言在测试发现时一同消失。
    internal static readonly IReadOnlyList<string> Expected = Array.AsReadOnly(
        new (char Prefix, int Count)[] { ('S', 14), ('R', 32), ('T', 14), ('A', 13), ('F', 13), ('K', 4), ('O', 2) }
            .SelectMany(g => Enumerable.Range(1, g.Count).Select(i => $"{g.Prefix}{i:00}")).ToArray());

    // 初始化阶段按控制台顺序串行写入，只读结果在初始化完成后交给各个测试。
    private readonly Dictionary<string, (bool Passed, string Detail)> _results = new(StringComparer.Ordinal);

    /// <summary>运行实际断言，并在分发结果前检查缺失、重复、额外编号及用例异常。</summary>
    /// <returns>离线回放和真实框架集成检查均完成时结束的任务。</returns>
    /// <exception cref="InvalidOperationException">测试记录与预期清单不一致或同一编号提交多次。</exception>
    public async Task InitializeAsync()
    {
        // 1. 先执行原始断言。额外的失败行可能来自场景异常，不能仅查预期键而将其忽略。
        var duplicates = new List<string>();
        void Record(string id, bool passed, string detail)
        {
            if (!_results.TryAdd(id, (passed, detail))) duplicates.Add($"{id} {detail}");
        }
        SimulationCases.Run(Record);
        await IntegrationCases.RunAsync(Record);

        // 2. 对比完整编号集合。记录异常的附加说明，以便还原被中断的场景。
        var missing = Expected.Except(_results.Keys).ToArray();
        var extra = _results.Keys.Except(Expected).Select(id => $"{id} {_results[id].Detail}").ToArray();
        if (missing.Length != 0 || extra.Length != 0 || duplicates.Count != 0)
            throw new InvalidOperationException(
                $"缺少 [{string.Join(", ", missing)}]，意外结果 [{string.Join(", ", extra)}]，重复 [{string.Join(", ", duplicates)}]。");
    }

    /// <summary>结束本轮检查。各模拟宿主由原场景释放，此处没有长驻时钟或文件句柄。</summary>
    /// <returns>已完成的清理任务。</returns>
    public Task DisposeAsync() => Task.CompletedTask;

    // 常规断言失败只影响其所属编号，完整保留原始诊断。
    internal void Verify(string id)
    {
        var result = _results[id];
        Assert.True(result.Passed, $"{id} {result.Detail}");
    }
}

/// <summary>为每个约定编号提供可单独发现、筛选并导出到 TRX 的 xUnit 测试。</summary>
/// <param name="run">由测试宿主创建并异步初始化的本类专用结果集。</param>
/// <remarks>测试发现只访问固定清单。实际运行由同一个夹具负责，避免按每条断言重复启动整个内核。</remarks>
public sealed class Acceptance(AcceptanceRun run) : IClassFixture<AcceptanceRun>
{
    /// <summary>按七组验收编号产生独立用例，清单中不得包含运行时对象。</summary>
    /// <value>可序列化的字符串参数表，每个预期编号一行。</value>
    public static TheoryData<string> Identifiers => new(AcceptanceRun.Expected);

    /// <summary>核对指定编号的布尔结论，失败时输出其场景原始观测。</summary>
    /// <param name="id">由 <see cref="Identifiers"/> 给出的唯一验收编号。</param>
    [Theory]
    [MemberData(nameof(Identifiers))]
    public void Check(string id) => run.Verify(id);
}
