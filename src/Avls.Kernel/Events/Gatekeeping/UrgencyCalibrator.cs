// ============================================================================
// 模块分层：Layer 2C - 紧迫度防抖与认知门控层 (Avls.Kernel.Events.Gatekeeping)
// 文件职责：实现马斯洛（Maslow）五级需求上限校准器 (UrgencyCalibrator)、感知注意力三级
//           分档枚举 (PerceptionAttentionBand) 与校准结果值对象 (CalibratedPerception)。
//           对业务插件上报的原始感知紧迫度执行刚性分层封顶、命名空间动态权重缩放与注意力区映射。
// 边界约束：本类严格保持 100% 业务语义失明，不感知任何具体生活领域指标名称，
//           仅依赖 UrgencyTier 枚举与 NamespaceId 值对象执行纯数值映射；
//           内部命名空间权重字典通过轻量读写同步锁保护，支持多线程并发读取与运行时动态调权。
// ============================================================================

using Avls.Kernel.Common;
using Avls.Kernel.Events.Contracts;

namespace Avls.Kernel.Events.Gatekeeping;

/// <summary>
/// 定义经马斯洛需求上限校准后的感知项在认知上下文编译器中所处的三级主观注意力分区。
/// </summary>
/// <remarks>
/// <para>分档边界不变式：</para>
/// <list type="bullet">
///   <item><description><c>[0.00, 0.30)</c>：<see cref="SilentSteadyState"/>（静默稳态区，完全省略不进入 Prompt，节省注意力与上下文预算）；</description></item>
///   <item><description><c>[0.30, 0.70)</c>：<see cref="AmbientBackground"/>（环境背景区，仅在背景感知栏呈现简短客观摘要）；</description></item>
///   <item><description><c>[0.70, 1.00]</c>：<see cref="FocalSomatic"/>（焦点体感区，以强烈第一人称主观体感嵌入核心意识区）。</description></item>
/// </list>
/// </remarks>
public enum PerceptionAttentionBand
{
    /// <summary>
    /// 静默稳态区（有效紧迫度 <c>&lt; 0.30</c>）：生理或环境状态平稳，对 AI 当前意识完全隐形。
    /// </summary>
    SilentSteadyState = 0,

    /// <summary>
    /// 环境背景区（有效紧迫度位于 <c>[0.30, 0.70)</c>）：存在轻微至中度感知线索，仅作为低侵扰背景提示展示。
    /// </summary>
    AmbientBackground = 1,

    /// <summary>
    /// 焦点体感区（有效紧迫度 <c>&gt;= 0.70</c>）：存在强烈生理/职责紧迫压力，使用第一人称体感文案重点突显。
    /// </summary>
    FocalSomatic = 2
}

/// <summary>
/// 表示单条环境感知采样经 <see cref="UrgencyCalibrator"/> 校准后的有效紧迫度与注意力分档结果。
/// </summary>
/// <remarks>
/// 不可变值类型记录，既可直接读取 <see cref="EffectiveUrgency"/> 与 <see cref="AttentionBand"/>，
/// 也支持通过隐式转换在纯数值上下文中直接作为有效紧迫度 <see cref="double"/> 使用。
/// </remarks>
/// <param name="Sample">参与本次校准的原始环境感知采样记录。</param>
/// <param name="EffectiveUrgency">经命名空间权重缩放与马斯洛需求层级硬封顶后的有效紧迫度（区间 <c>[0.0, 1.0]</c>）。</param>
/// <param name="AttentionBand">根据 <paramref name="EffectiveUrgency"/> 划分的三级主观注意力归属区间。</param>
public readonly record struct CalibratedPerception(
    PerceptionSample Sample,
    double EffectiveUrgency,
    PerceptionAttentionBand AttentionBand)
{
    /// <summary>
    /// 将校准结果隐式转换为校准后的有效紧迫度标量值（<see cref="EffectiveUrgency"/>）。
    /// </summary>
    /// <remarks>纯值投影转换，无任何分配或副作用。</remarks>
    /// <param name="calibrated">待提取分值的校准结果实例。</param>
    /// <returns>有效紧迫度分值。</returns>
    public static implicit operator double(CalibratedPerception calibrated) => calibrated.EffectiveUrgency;
}

/// <summary>
/// 马斯洛（Maslow）五级需求优先级紧迫度上限校准器。
/// </summary>
/// <remarks>
/// <para>校准机制与防通胀设计：</para>
/// <list type="bullet">
///   <item><description>在开放插件生态中，若允许插件直接决定最终唤醒紧迫度，休闲娱乐插件可能因数值调参失当报出 <c>0.90</c>，从而不当打断“深度睡眠”或“工作考勤”。</description></item>
///   <item><description>本校准器按照 <see cref="UrgencyTier"/> 实施硬上限截断：<see cref="UrgencyTier.Critical"/>=<c>1.00</c>、<see cref="UrgencyTier.Survival"/>=<c>0.95</c>、<see cref="UrgencyTier.Obligation"/>=<c>0.85</c>、<see cref="UrgencyTier.Affective"/>=<c>0.65</c>、<see cref="UrgencyTier.Leisure"/>=<c>0.45</c>。</description></item>
///   <item><description>支持按 <see cref="NamespaceId"/> 配置初始及运行时动态灵敏度乘数（默认 <c>1.0</c>），核心计算公式为：<c>EffectiveUrgency = Math.Min(GetTierCap(tier), Math.Clamp(rawUrgency, 0.0, 1.0) * nsWeight)</c>。</description></item>
///   <item><description>线程安全保证：内部权重字典通过专用轻量同步锁保护，支持多线程高频并发校准与运行时动态调整命名空间权重。</description></item>
/// </list>
/// </remarks>
public sealed class UrgencyCalibrator
{
    /// <summary>
    /// 第 0 级（<see cref="UrgencyTier.Critical"/>，系统极端危机或强制中断级）的有效紧迫度硬上限常量（值为 <c>1.00</c>）。
    /// </summary>
    /// <remarks>仅用于生命体征崩溃或环境不可抗力等最高危场景，允许校准结果直达紧迫度满值 <c>1.00</c>。</remarks>
    public const double CriticalCap = 1.00;

    /// <summary>
    /// 第 1 级（<see cref="UrgencyTier.Survival"/>，生理安全与生存刚需级）的有效紧迫度硬上限常量（值为 <c>0.95</c>）。
    /// </summary>
    /// <remarks>对应严重饥饿、极度困倦、急性病痛等基础生理需求，允许跨越第 3 档危急阈值（默认 <c>0.92</c>）。</remarks>
    public const double SurvivalCap = 0.95;

    /// <summary>
    /// 第 2 级（<see cref="UrgencyTier.Obligation"/>，社会契约与刚性职责级）的有效紧迫度硬上限常量（值为 <c>0.85</c>）。
    /// </summary>
    /// <remarks>对应上班考勤、车票发车倒计时等刚性社会义务，最高可进入第 2 档紧迫水位（默认 <c>0.80</c>）。</remarks>
    public const double ObligationCap = 0.85;

    /// <summary>
    /// 第 3 级（<see cref="UrgencyTier.Affective"/>，日常情感与人际社交级）的有效紧迫度硬上限常量（值为 <c>0.65</c>）。
    /// </summary>
    /// <remarks>对应好友普通私聊、孤独感等社交诉求，最高恰好触及第 1 档提醒水位（默认 <c>0.65</c>）。</remarks>
    public const double AffectiveCap = 0.65;

    /// <summary>
    /// 第 4 级（<see cref="UrgencyTier.Leisure"/>，休闲娱乐与自发探索级）的有效紧迫度硬上限常量（值为 <c>0.45</c>）。
    /// </summary>
    /// <remarks>对应刷短视频、闲逛念头等低优欲望，硬封顶在背景注意力区（<c>0.45</c>），绝不会升入焦点体感区或打断正事。</remarks>
    public const double LeisureCap = 0.45;

    /// <summary>
    /// 未显式配置权重覆写时的默认命名空间紧迫度乘数（值为 <c>1.0</c>）。
    /// </summary>
    /// <remarks>当插件命名空间未单独设置权重时，其钳制后的原始紧迫度按 <c>1.0</c> 原比例直接参与马斯洛层级上限比较。</remarks>
    public const double DefaultNamespaceWeight = 1.0;

    /// <summary>
    /// 从静默稳态区进入环境背景注意力区的有效紧迫度下界阈值（值为 <c>0.30</c>）。
    /// </summary>
    /// <remarks>有效紧迫度低于此阈值时归类为 <see cref="PerceptionAttentionBand.SilentSteadyState"/>。</remarks>
    public const double AmbientAttentionThreshold = 0.30;

    /// <summary>
    /// 从环境背景区升入焦点体感注意力区的有效紧迫度下界阈值（值为 <c>0.70</c>）。
    /// </summary>
    /// <remarks>有效紧迫度达到或超过此阈值时归类为 <see cref="PerceptionAttentionBand.FocalSomatic"/>。</remarks>
    public const double FocalAttentionThreshold = 0.70;

    /// <summary>
    /// 保护 <see cref="_namespaceWeights"/> 读写一致性的轻量级内存同步锁。
    /// </summary>
    private readonly object _weightsLock = new();

    /// <summary>
    /// 按源插件命名空间索引的可调紧迫度权重乘数表；所有值均严格满足有限非负实数不变式（<c>&gt;= 0.0</c>）。
    /// </summary>
    private readonly Dictionary<NamespaceId, double> _namespaceWeights = [];

    /// <summary>
    /// 初始化 <see cref="UrgencyCalibrator"/> 实例，并加载可选的初始命名空间紧迫度权重乘数映射表。
    /// </summary>
    /// <remarks>
    /// 构造过程会逐项校验传入的命名空间标识有效性及权重数值合法性（拒绝负数、<see cref="double.NaN"/> 与无穷大），
    /// 并深拷贝至内部受锁保护的独立字典中，隔绝外部字典后续修改带来的非预期副作用。
    /// </remarks>
    /// <param name="namespaceWeights">可选的各插件命名空间初始紧迫度缩放乘数映射表（如传入 <see cref="Dictionary{TKey,TValue}"/>）；未包含的命名空间默认按 <see cref="DefaultNamespaceWeight"/>（<c>1.0</c>）处理。</param>
    /// <exception cref="ArgumentException">当字典中存在未初始化（<c>!IsValid</c>）的 <see cref="NamespaceId"/> 键时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当任一权重乘数为负数、<see cref="double.NaN"/> 或无穷大时抛出。</exception>
    public UrgencyCalibrator(IReadOnlyDictionary<NamespaceId, double>? namespaceWeights = null)
    {
        if (namespaceWeights is null || namespaceWeights.Count == 0)
        {
            return;
        }

        foreach (var (ns, weight) in namespaceWeights)
        {
            ValidateNamespaceAndWeight(ns, weight, nameof(namespaceWeights));
            _namespaceWeights[ns] = weight;
        }
    }

    /// <summary>
    /// 查询指定马斯洛需求优先级层级对应的有效紧迫度硬上限（取值集合 <c>{1.00, 0.95, 0.85, 0.65, 0.45}</c>）。
    /// </summary>
    /// <remarks>
    /// 纯函数无状态查表：无论原始紧迫度或命名空间放大权重多高，经本层级校准后的有效紧迫度绝不会突破此方法返回的封顶阈值。
    /// </remarks>
    /// <param name="tier">感知指标所属的马斯洛需求层级枚举值。</param>
    /// <returns>该需求层级允许的最高有效紧迫度上限值。</returns>
    /// <exception cref="ArgumentOutOfRangeException">当传入未定义的 <see cref="UrgencyTier"/> 枚举值时抛出。</exception>
    public static double GetTierCap(UrgencyTier tier) => tier switch
    {
        UrgencyTier.Critical => CriticalCap,
        UrgencyTier.Survival => SurvivalCap,
        UrgencyTier.Obligation => ObligationCap,
        UrgencyTier.Affective => AffectiveCap,
        UrgencyTier.Leisure => LeisureCap,
        _ => throw new ArgumentOutOfRangeException(nameof(tier), tier, $"未知的马斯洛需求优先级层级：{tier}。")
    };

    /// <summary>
    /// 根据校准后的有效紧迫度将其归类至三级主观注意力分区（<c>&lt;0.30</c> 静默、<c>[0.30, 0.70)</c> 背景、<c>&gt;=0.70</c> 焦点体感）。
    /// </summary>
    /// <remarks>
    /// 供上下文拼装器决定忽略该感知项、展示简短环境提示还是高亮第一人称生理体感文案。
    /// </remarks>
    /// <param name="effectiveUrgency">待分档的有效紧迫度分值（不能为 <see cref="double.NaN"/> 或无穷大）。</param>
    /// <returns>对应的 <see cref="PerceptionAttentionBand"/> 注意力区间枚举。</returns>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="effectiveUrgency"/> 为 <see cref="double.NaN"/> 或无穷大时抛出。</exception>
    public static PerceptionAttentionBand ClassifyAttentionBand(double effectiveUrgency)
    {
        if (double.IsNaN(effectiveUrgency) || double.IsInfinity(effectiveUrgency))
        {
            throw new ArgumentOutOfRangeException(nameof(effectiveUrgency), effectiveUrgency, "有效紧迫度不能为 NaN 或无穷大。");
        }

        if (effectiveUrgency < AmbientAttentionThreshold)
        {
            return PerceptionAttentionBand.SilentSteadyState;
        }

        if (effectiveUrgency < FocalAttentionThreshold)
        {
            return PerceptionAttentionBand.AmbientBackground;
        }

        return PerceptionAttentionBand.FocalSomatic;
    }

    /// <summary>
    /// 查询指定命名空间的当前紧迫度权重缩放乘数；若未单独配置则返回基准值 <see cref="DefaultNamespaceWeight"/>（<c>1.0</c>）。
    /// </summary>
    /// <remarks>内部通过同步锁线程安全读取当前生效权重。</remarks>
    /// <param name="source">待查询的源插件或内核命名空间标识。</param>
    /// <returns>配置在该命名空间上的非负有限紧迫度权重乘数。</returns>
    public double GetNamespaceWeight(NamespaceId source)
    {
        lock (_weightsLock)
        {
            return _namespaceWeights.TryGetValue(source, out var weight)
                ? weight
                : DefaultNamespaceWeight;
        }
    }

    /// <summary>
    /// 在运行时动态设置或更新指定命名空间的紧迫度缩放权重乘数。
    /// </summary>
    /// <remarks>
    /// 更新后立即对后续所有校准调用生效，但即使调高权重，最终有效紧迫度仍严格受限于各指标所属 <see cref="UrgencyTier"/> 的硬上限。线程安全。
    /// </remarks>
    /// <param name="source">目标业务插件或内核命名空间标识（必须已有效初始化）。</param>
    /// <param name="weight">新的紧迫度缩放乘数（必须为有限非负实数）。</param>
    /// <exception cref="ArgumentException">当 <paramref name="source"/> 未有效初始化时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="weight"/> 为负数、<see cref="double.NaN"/> 或无穷大时抛出。</exception>
    public void SetNamespaceWeight(NamespaceId source, double weight)
    {
        ValidateNamespaceAndWeight(source, weight, nameof(weight));
        lock (_weightsLock)
        {
            _namespaceWeights[source] = weight;
        }
    }

    /// <summary>
    /// 根据源命名空间权重与马斯洛需求层级上限，将插件上报的原始紧迫度校准为标准有效紧迫度数值。
    /// </summary>
    /// <remarks>
    /// <para>分步执行逻辑：</para>
    /// <list type="number">
    ///   <item><description>校验 <paramref name="source"/> 命名空间已有效初始化，且 <paramref name="rawUrgency"/> 不是 <see cref="double.NaN"/> 或无穷大；</description></item>
    ///   <item><description>将 <paramref name="rawUrgency"/> 钳制收敛至标准闭区间 <c>[0.0, 1.0]</c>；</description></item>
    ///   <item><description>乘以 <see cref="GetNamespaceWeight"/> 对应的命名空间权重系数；</description></item>
    ///   <item><description>以 <see cref="GetTierCap"/> 返回的需求层级硬上限执行 <see cref="Math.Min(double,double)"/> 封顶截断并返回结果。</description></item>
    /// </list>
    /// </remarks>
    /// <param name="source">上报感知项的源命名空间标识。</param>
    /// <param name="tier">该感知项归属的马斯洛需求优先级层级。</param>
    /// <param name="rawUrgency">插件自评的原始紧迫度分值（超出 <c>[0.0, 1.0]</c> 的有限实数将自动钳制）。</param>
    /// <returns>严格落在 <c>[0.0, GetTierCap(tier)]</c> 区间内的有效紧迫度分值。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="source"/> 未有效初始化时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="rawUrgency"/> 为 <see cref="double.NaN"/> 或无穷大，或 <paramref name="tier"/> 非法时抛出。</exception>
    public double Calibrate(NamespaceId source, UrgencyTier tier, double rawUrgency)
    {
        if (!source.IsValid)
        {
            throw new ArgumentException("参与紧迫度校准的源命名空间 Source 未有效初始化。", nameof(source));
        }

        if (double.IsNaN(rawUrgency) || double.IsInfinity(rawUrgency))
        {
            throw new ArgumentOutOfRangeException(nameof(rawUrgency), rawUrgency, "原始紧迫度不能为 NaN 或无穷大。");
        }

        var tierCap = GetTierCap(tier);
        var clampedRaw = Math.Clamp(rawUrgency, 0.0, 1.0);
        var nsWeight = GetNamespaceWeight(source);
        return Math.Min(tierCap, clampedRaw * nsWeight);
    }

    /// <summary>
    /// 对一条完整的环境感知采样记录（<see cref="PerceptionSample"/>）执行紧迫度上限校准与三级主观注意力分区映射。
    /// </summary>
    /// <remarks>
    /// 先验证采样非空并计算有效紧迫度，再结合 <see cref="ClassifyAttentionBand"/> 一次性产出不可变 <see cref="CalibratedPerception"/>。
    /// </remarks>
    /// <param name="sample">插件上报的环境感知采样数据点。</param>
    /// <returns>包含校准后有效紧迫度与注意力分档枚举的 <see cref="CalibratedPerception"/>。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="sample"/> 为 <see langword="null"/> 时抛出。</exception>
    public CalibratedPerception Calibrate(PerceptionSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        var effective = Calibrate(sample.Source, sample.Tier, sample.RawUrgency);
        var attentionBand = ClassifyAttentionBand(effective);
        return new CalibratedPerception(sample, effective, attentionBand);
    }

    /// <summary>
    /// 统一校验命名空间标识初始化状态与紧迫度权重乘数的非负有限实数约束。
    /// </summary>
    /// <param name="ns">待校验的命名空间标识。</param>
    /// <param name="weight">待校验的权重乘数。</param>
    /// <param name="weightParamName">抛出参数越界异常时绑定的参数名称。</param>
    private static void ValidateNamespaceAndWeight(NamespaceId ns, double weight, string weightParamName)
    {
        if (!ns.IsValid)
        {
            throw new ArgumentException("紧迫度权重配置中的命名空间标识 NamespaceId 未有效初始化。", nameof(ns));
        }

        if (double.IsNaN(weight) || double.IsInfinity(weight) || weight < 0.0)
        {
            throw new ArgumentOutOfRangeException(
                weightParamName,
                weight,
                $"命名空间 '{ns}' 的紧迫度权重乘数必须为有限非负实数。");
        }
    }
}
