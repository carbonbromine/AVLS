// ============================================================================
// 模块分层：Adapter - 决策端口（Avls.Decisions）
// 文件职责：约束离线策略、人工和语言模型的输入输出。这个程序集不引用框架、内核和任何世界实现。
// ============================================================================

using Avls.LifeModel;

namespace Avls.Decisions;

/// <summary>只交给应用的提案。来源和说明用于人类复查，均不会当作事实写入模拟。</summary>
/// <param name="Intent">正式送给核心的意图。</param>
/// <param name="By">决策来源，例如人工、离线策略或模型。</param>
/// <param name="Note">可公开的策略摘要或错误分类，不能存储密钥或原始网络回包。</param>
public sealed record Proposal(Intent Intent, string By = "manual", string Note = "");

/// <summary>人物的一次决策。实现者拿不到写状态、提交命令或查询审计的句柄。</summary>
/// <remarks>实现应尊重取消信号。仅从当前清单挑选一步，展示文字和本地备注不具有结算权限。</remarks>
public interface IPolicy
{
    /// <summary>在已提交的两次内核操作之间选择一步，无权宣布结果。</summary>
    /// <param name="view">本人当前可知信息的独立副本。</param>
    /// <param name="cancellationToken">应用停止或调用者撤销。</param>
    /// <returns>本轮提案，仍须通过核心校验。</returns>
    ValueTask<Proposal> ChooseAsync(Perspective view, CancellationToken cancellationToken = default);
}
