// ============================================================================
// 模块分层：Domain / Agent（Avls.Life.Agent）
// 文件职责：提供一次性纯文本请求的无状态模型接口。
// ============================================================================

namespace Avls.Life.Agent;

/// <summary>固定要求和调用方提供的文字之间的一次无工具对话。</summary>
/// <remarks>没有框架引用、工具调用、可变世界上下文或隐式会话历史。</remarks>
public interface ILanguageModel
{
    /// <summary>完成一次无工具纯文本对话。</summary>
    /// <param name="instruction">本次固定要求。</param>
    /// <param name="experience">本次输入。</param>
    /// <param name="cancellation">本次服务等待的截止信号。</param>
    /// <returns>仅返回回答正文，不混入服务端诊断。</returns>
    Task<string> CompleteAsync(string instruction, string experience, CancellationToken cancellation);
}
