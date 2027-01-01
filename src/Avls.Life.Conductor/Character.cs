// ============================================================================
// 模块分层：Domain / Conductor（Avls.Life.Conductor）
// 文件职责：以 Mind 提供的模板进行无工具的草拟、选择与核对。
// ============================================================================

using Avls.Life.Agent;
using Avls.Life.Mind;

namespace Avls.Life.Conductor;

/// <summary>可替换的自然语言角色接口，具体实现不掌握轮号与程序执行权。</summary>
public interface ICharacter
{
    /// <summary>根据此刻所知形成一个意图。</summary>
    /// <param name="experience">本轮完整的 Mind 叙述。</param>
    /// <param name="cancellation">服务侧取消信号。</param>
    /// <returns>拟采取的做法，允许暂缓或表达目前不支持的愿望。</returns>
    Task<string> DecideAsync(string experience, CancellationToken cancellation);
}

/// <summary>在 Mind 明确呈现待核对的做法时复核本意。输入始终只有主观叙述。</summary>
/// <remarks>驱动根据窗口元数据选择调用时机，不通过解析角色读到的消息或历史文字切换模式。</remarks>
public interface IReviewingCharacter : ICharacter
{
    /// <summary>对照自己的原话、时机和建议做法，允许拒绝或重新选择。</summary>
    /// <param name="experience">本轮真正呈现给角色的自然语言。</param>
    /// <param name="cancellation">当前等待截止信号。</param>
    /// <returns>仍由角色给出的一句话，不直接形成做法的授权。</returns>
    Task<string> ReviewAsync(string experience, CancellationToken cancellation);
}

/// <summary>在角色视野内先形成简短打算，再独立复核可行性和当下优先级。</summary>
/// <remarks>无跨轮私有事实缓存。草稿没有执行权，也不写入经历；失败不擅自替角色选择。</remarks>
public sealed class Character : IReviewingCharacter, IEngagedCharacter
{
    private readonly ILanguageModel _model;
    private readonly MindPrompts _prompts;

    /// <summary>绑定只接受文字的语言服务。</summary>
    /// <param name="model">一次会话内复用的服务，由创建方管理生命周期。</param>
    /// <param name="prompts">由 Mind 提供的文字设置，省略时使用其默认版本。</param>
    /// <exception cref="ArgumentNullException">没有提供服务。</exception>
    public Character(ILanguageModel model, MindPrompts? prompts = null)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _prompts = prompts ?? MindPrompts.Default;
    }

    internal Character Bind(MindPrompts prompts) => _prompts == prompts ? this : new(_model, prompts);

    /// <inheritdoc/>
    public Task<string> WeighAsync(string experience, string preference, CancellationToken cancellation) =>
        WeighAsync(experience, preference, false, cancellation);

    /// <inheritdoc/>
    public Task<string> WeighAsync(string experience, string preference, bool canPause, CancellationToken cancellation) =>
        _model.CompleteAsync(canPause ? _prompts.DuringPause : _prompts.During, experience, cancellation);

    /// <summary>在明确核对时直接对照原意，不再以新草稿取代原句。</summary>
    /// <param name="experience">包含本人原句和当前待核对做法的叙述。</param>
    /// <param name="cancellation">由本次角色等待预算控制。</param>
    /// <returns>一次独立核对回答，仍须通过原窗口和服务时效检查。</returns>
    public Task<string> ReviewAsync(string experience, CancellationToken cancellation) =>
        _model.CompleteAsync(_prompts.Review, experience, cancellation);

    /// <summary>两次输入都保持相同的当下认识，区分草稿与事实，超限时停止。</summary>
    /// <param name="experience">只来自 Mind 的主观文字。</param>
    /// <param name="cancellation">两次调用共享的取消和超时预算。</param>
    /// <returns>最终意图，不含草稿和服务元数据。</returns>
    /// <exception cref="InvalidDataException">草稿为空、过长或无法作为一句话展示。</exception>
    public async Task<string> DecideAsync(string experience, CancellationToken cancellation)
    {
        // 1. 草稿只是自身愿望，绝不回写业务层或作为新一轮观察。
        string draft = (await _model.CompleteAsync(_prompts.Draft, experience, cancellation).ConfigureAwait(false)).Trim();
        if (draft.Length is < 1 or > 240 || draft.Any(char.IsControl)) throw new InvalidDataException("无效打算。");
        cancellation.ThrowIfCancellationRequested();

        // 2. 复核使用同一段观察。真实世界可能已变化，提交时由 Mind 重新检查。
        string material = new PromptTemplate(_prompts.DraftLayout, 5000).Render(new Dictionary<string, string>
        {
            ["experience"] = experience, ["draft"] = draft
        });
        return await _model.CompleteAsync(_prompts.Choose, material, cancellation).ConfigureAwait(false);
    }
}

/// <summary>只在原行动进行期间选择继续、放弃或在许可时搁置。不会收到活动身份、分值或业务视图。</summary>
public interface IEngagedCharacter : ICharacter
{
    /// <summary>本人决定是否维持本次投入，允许与当时的主观倾向不同。</summary>
    /// <param name="experience">Mind 本次实际呈现的叙述。</param>
    /// <param name="preference">可供参考的一句自然语言。</param>
    /// <param name="cancellation">本次决定的服务预算。</param>
    /// <returns>本次允许的在办表态之一。</returns>
    Task<string> WeighAsync(string experience, string preference, CancellationToken cancellation);

    /// <summary>只根据本次窗口的能力选择提示。保留旧角色实现按原有方式决策的能力。</summary>
    /// <param name="experience">本次主观叙述。</param>
    /// <param name="preference">角色自己的主观倾向，与可选范围彼此独立。</param>
    /// <param name="canPause">本轮是否同时允许保留进度。</param>
    /// <param name="cancellation">本次决定的服务预算。</param>
    /// <returns>本次允许的在办表态之一。</returns>
    Task<string> WeighAsync(string experience, string preference, bool canPause, CancellationToken cancellation) =>
        WeighAsync(experience, preference, cancellation);
}
