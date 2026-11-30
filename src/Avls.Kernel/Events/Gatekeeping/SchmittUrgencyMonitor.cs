// ============================================================================
// 模块分层：Layer 2C - 紧迫度防抖与认知门控层 (Avls.Kernel.Events.Gatekeeping)
// 文件职责：实现基于施密特触发器（Schmitt Trigger）迟滞回差带与分级冷却期的环境感知
//           越界监测器 (SchmittUrgencyMonitor)、水位带规则定义 (UrgencyBandRule) 及
//           标准三档配置模型 (SchmittMonitorOptions)，根治连续生理数值微幅震荡刷屏。
// 边界约束：1. 严格校验 sample.Source.OwnsTopic(sample.MetricKey)，杜绝跨插件伪造指标；
//           2. 仅依据校准后数值、水位阈值与模拟时钟差值判定触发，绝不解析具体业务词义；
//           3. 采用“锁内纯内存状态演进 + 锁外异步总线广播”模式，避免异步回调重入死锁。
// ============================================================================

using Avls.Kernel.Common;
using Avls.Kernel.Events.Contracts;
using Avls.Kernel.Events.Routing;

namespace Avls.Kernel.Events.Gatekeeping;

/// <summary>
/// 表示施密特紧迫度监测器中单档水位线的触发阈值与同档重复告警静默冷却规则。
/// </summary>
/// <remarks>
/// 多条规则组合使用时必须按 <see cref="Threshold"/> 严格升序排列（例如 <c>notice: 0.65 -&gt; urgent: 0.80 -&gt; critical: 0.92</c>）。
/// </remarks>
public sealed record UrgencyBandRule
{
    /// <summary>
    /// 该水位档的人类可读标识名称（例如 <c>"notice"</c>、<c>"urgent"</c>、<c>"critical"</c>）。
    /// </summary>
    /// <remarks>构造时自动修剪首尾空白，不能为空白字符串。</remarks>
    public string BandName { get; }

    /// <summary>
    /// 正向进入该水位档所需的有效紧迫度下界阈值（位于区间 <c>(0.0, 1.0]</c>）。
    /// </summary>
    /// <remarks>当指标有效紧迫度达到或超过此值时即视为静态命中本档位。</remarks>
    public double Threshold { get; }

    /// <summary>
    /// 持续驻留在该水位档期间两次重复告警之间的静默冷却模拟分钟数（非负有限实数）。
    /// </summary>
    /// <remarks>冷却期内唯有向上跨越至更高档位才允许立即破除静默提前告警。</remarks>
    public double CooldownMinutes { get; }

    /// <summary>
    /// 由 <see cref="CooldownMinutes"/> 换算得到的标准 <see cref="TimeSpan"/> 冷却时间跨度。
    /// </summary>
    /// <remarks>供内部模拟时钟差值比对直接读取，避免每次采样重复构造 <see cref="TimeSpan"/>。</remarks>
    public TimeSpan Cooldown { get; }

    /// <summary>
    /// 使用档位名称、紧迫度阈值与模拟分钟冷却时长构造一条不可变 <see cref="UrgencyBandRule"/>。
    /// </summary>
    /// <remarks>构造阶段立即校验名称非空、阈值位于 <c>(0.0, 1.0]</c> 且冷却分钟数非负有限。</remarks>
    /// <param name="bandName">档位标识名称（如 <c>"notice"</c>）。</param>
    /// <param name="threshold">正向触发阈值（区间 <c>(0.0, 1.0]</c>）。</param>
    /// <param name="cooldownMinutes">同档重复提醒冷却模拟分钟数（<c>&gt;= 0.0</c>）。</param>
    /// <exception cref="ArgumentException">当 <paramref name="bandName"/> 为空白时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="threshold"/> 或 <paramref name="cooldownMinutes"/> 越界时抛出。</exception>
    public UrgencyBandRule(string bandName, double threshold, double cooldownMinutes)
    {
        if (string.IsNullOrWhiteSpace(bandName))
        {
            throw new ArgumentException("紧迫度水位档名称不能为空白字符串。", nameof(bandName));
        }

        if (double.IsNaN(threshold) || double.IsInfinity(threshold) || threshold <= 0.0 || threshold > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(threshold), threshold, "水位档触发阈值必须位于区间 (0.0, 1.0] 内。");
        }

        if (double.IsNaN(cooldownMinutes) || double.IsInfinity(cooldownMinutes) || cooldownMinutes < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(cooldownMinutes), cooldownMinutes, "水位档冷却分钟数必须为有限非负实数。");
        }

        BandName = bandName.Trim();
        Threshold = threshold;
        CooldownMinutes = cooldownMinutes;
        Cooldown = TimeSpan.FromMinutes(cooldownMinutes);
    }

    /// <summary>
    /// 使用档位名称、紧迫度阈值与 <see cref="TimeSpan"/> 冷却时长构造一条不可变 <see cref="UrgencyBandRule"/>。
    /// </summary>
    /// <remarks>内部将 <paramref name="cooldown"/> 折算为总分钟数并执行同等合法性校验。</remarks>
    /// <param name="bandName">档位标识名称。</param>
    /// <param name="threshold">正向触发阈值（区间 <c>(0.0, 1.0]</c>）。</param>
    /// <param name="cooldown">同档重复提醒冷却时长（不得小于 <see cref="TimeSpan.Zero"/>）。</param>
    public UrgencyBandRule(string bandName, double threshold, TimeSpan cooldown)
        : this(bandName, threshold, cooldown.TotalMinutes)
    {
    }
}

/// <summary>
/// 定义施密特紧迫度监测器（<see cref="SchmittUrgencyMonitor"/>）的标准三级水位阈值、对应冷却周期与向下复位迟滞裕量配置。
/// </summary>
/// <remarks>
/// <para>默认参数对齐微内核标准规范：</para>
/// <list type="bullet">
///   <item><description>第 1 档（提醒档 Notice）：阈值 <c>0.65</c>，同档重复提醒冷却期 <c>25</c> 模拟分钟；</description></item>
///   <item><description>第 2 档（紧迫档 Urgent）：阈值 <c>0.80</c>，同档重复提醒冷却期 <c>10</c> 模拟分钟；</description></item>
///   <item><description>第 3 档（危急档 Critical）：阈值 <c>0.92</c>，同档重复提醒冷却期 <c>3</c> 模拟分钟；</description></item>
///   <item><description>迟滞复位裕量（HysteresisMargin）：<c>0.05</c>，即处于档位 <c>k</c> 的指标必须回落至 <c>T_k - 0.05</c> 及以下才会向下退档复位。</description></item>
/// </list>
/// </remarks>
public sealed record SchmittMonitorOptions
{
    /// <summary>
    /// 第 1 档（提醒档 Notice）的正向跨带触发紧迫度阈值（默认 <c>0.65</c>）。
    /// </summary>
    /// <remarks>取值不变式：必须位于开区间 <c>(0.0, 1.0)</c> 内，且严格小于 <see cref="UrgentThreshold"/>。</remarks>
    public double NoticeThreshold { get; init; } = 0.65;

    /// <summary>
    /// 感知指标持续停留在第 1 档（提醒档 Notice）期间两次告警之间的最小模拟时钟静默冷却间隔（默认 <c>25</c> 分钟）。
    /// </summary>
    /// <remarks>取值不变式：不得小于 <see cref="TimeSpan.Zero"/>。</remarks>
    public TimeSpan NoticeCooldown { get; init; } = TimeSpan.FromMinutes(25);

    /// <summary>
    /// 第 2 档（紧迫档 Urgent）的正向跨带触发紧迫度阈值（默认 <c>0.80</c>）。
    /// </summary>
    /// <remarks>取值不变式：必须严格大于 <see cref="NoticeThreshold"/> 且严格小于 <see cref="CriticalThreshold"/>。</remarks>
    public double UrgentThreshold { get; init; } = 0.80;

    /// <summary>
    /// 感知指标持续停留在第 2 档（紧迫档 Urgent）期间两次告警之间的最小模拟时钟静默冷却间隔（默认 <c>10</c> 分钟）。
    /// </summary>
    /// <remarks>取值不变式：不得小于 <see cref="TimeSpan.Zero"/>。</remarks>
    public TimeSpan UrgentCooldown { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// 第 3 档（危急档 Critical）的正向跨带触发紧迫度阈值（默认 <c>0.92</c>）。
    /// </summary>
    /// <remarks>取值不变式：必须严格大于 <see cref="UrgentThreshold"/> 且小于等于 <c>1.0</c>。</remarks>
    public double CriticalThreshold { get; init; } = 0.92;

    /// <summary>
    /// 感知指标持续停留在第 3 档（危急档 Critical）期间两次告警之间的最小模拟时钟静默冷却间隔（默认 <c>3</c> 分钟）。
    /// </summary>
    /// <remarks>取值不变式：不得小于 <see cref="TimeSpan.Zero"/>。</remarks>
    public TimeSpan CriticalCooldown { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// 施密特触发器向下解除档位锁存所需的回差裕量（默认 <c>0.05</c>）。
    /// </summary>
    /// <remarks>取值不变式：必须满足 <c>0.0 &lt;= HysteresisMargin &lt;= NoticeThreshold</c>。</remarks>
    public double HysteresisMargin { get; init; } = 0.05;

    /// <summary>
    /// 完整核验三级水位阈值严格递增不变式、回差裕量合法边界及三档冷却时长非负约束。
    /// </summary>
    /// <remarks>在构造 <see cref="SchmittUrgencyMonitor"/> 时自动调用，阻断倒挂或越界参数。</remarks>
    /// <exception cref="ArgumentOutOfRangeException">当任一阈值越界、未严格递增、回差裕量越界或冷却期为负数时抛出。</exception>
    public void Validate()
    {
        if (double.IsNaN(NoticeThreshold) || double.IsInfinity(NoticeThreshold) || NoticeThreshold <= 0.0 || NoticeThreshold >= 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(NoticeThreshold), NoticeThreshold, "NoticeThreshold 必须位于开区间 (0.0, 1.0) 内。");
        }

        if (double.IsNaN(UrgentThreshold) || double.IsInfinity(UrgentThreshold) || UrgentThreshold <= NoticeThreshold || UrgentThreshold >= 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(UrgentThreshold), UrgentThreshold, "UrgentThreshold 必须严格大于 NoticeThreshold 且小于 1.0。");
        }

        if (double.IsNaN(CriticalThreshold) || double.IsInfinity(CriticalThreshold) || CriticalThreshold <= UrgentThreshold || CriticalThreshold > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(CriticalThreshold), CriticalThreshold, "CriticalThreshold 必须严格大于 UrgentThreshold 且不超过 1.0。");
        }

        if (double.IsNaN(HysteresisMargin) || double.IsInfinity(HysteresisMargin) || HysteresisMargin < 0.0 || HysteresisMargin > NoticeThreshold)
        {
            throw new ArgumentOutOfRangeException(nameof(HysteresisMargin), HysteresisMargin, "HysteresisMargin 必须为非负有限实数且不超过最低档位阈值 NoticeThreshold。");
        }

        if (NoticeCooldown < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(NoticeCooldown), NoticeCooldown, "NoticeCooldown 冷却时长不能为负数。");
        }

        if (UrgentCooldown < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(UrgentCooldown), UrgentCooldown, "UrgentCooldown 冷却时长不能为负数。");
        }

        if (CriticalCooldown < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(CriticalCooldown), CriticalCooldown, "CriticalCooldown 冷却时长不能为负数。");
        }
    }

    /// <summary>
    /// 将当前三档配置导出为按阈值升序排列的不可变 <see cref="UrgencyBandRule"/> 规则数组。
    /// </summary>
    /// <remarks>先执行 <see cref="Validate"/> 确保配置合法，再依次构建 <c>notice</c>、<c>urgent</c>、<c>critical</c> 三档规则。</remarks>
    /// <returns>包含标准三级水位带的只读列表。</returns>
    public IReadOnlyList<UrgencyBandRule> ToBandRules()
    {
        Validate();
        return
        [
            new UrgencyBandRule("notice", NoticeThreshold, NoticeCooldown),
            new UrgencyBandRule("urgent", UrgentThreshold, UrgentCooldown),
            new UrgencyBandRule("critical", CriticalThreshold, CriticalCooldown)
        ];
    }
}

/// <summary>
/// 基于施密特触发器（Schmitt Trigger）迟滞回差带与分级冷却期的感知紧迫度越界监测器。
/// </summary>
/// <remarks>
/// <para>状态机核心规则：</para>
/// <list type="number">
///   <item><description><b>命名空间归属鉴权</b>：每条采样必须通过 <see cref="NamespaceId.OwnsTopic"/> 验证 <c>MetricKey</c> 归属权，防止插件伪造跨命名空间生理/环境告警。</description></item>
///   <item><description><b>回落迟滞复位</b>：对每个 <c>MetricKey</c> 独立维护当前激活档位（零基索引 <c>-1=未激活, 0..N-1=各档位</c>；对应一基档位等级 <c>0=无, 1=Notice, 2=Urgent, 3=Critical</c>）。当新采样有效紧迫度 <c>u &lt;= T_k - HysteresisMargin</c> 时逐级向下退档复位；在 <c>(T_k - HysteresisMargin, T_k)</c> 死区内保持原档位锁存防震荡。</description></item>
///   <item><description><b>跨带跃升与冷却重提醒</b>：仅当目标档位高于回落判定后的驻留档位（向上跨入更高紧迫水位），或维持在同一激活档位且距上次触发已满该档冷却期（<c>clock.Now - LastTriggeredSimAt &gt;= Cooldown_k</c>）时，才生成 <see cref="KernelTopics.UrgencyCrossed"/> 软唤醒事件。</description></item>
/// </list>
/// </remarks>
public sealed class SchmittUrgencyMonitor
{
    /// <summary>
    /// 指示感知项未激活任何水位档的一基档位等级常量（值为 <c>0</c>，对应零基索引 <c>-1</c>）。
    /// </summary>
    /// <remarks>处于该等级的指标处于安全静默区。</remarks>
    public const int BandNone = 0;

    /// <summary>
    /// 指示感知项处于第 1 档（提醒档 Notice）的一基档位等级常量（值为 <c>1</c>，对应零基索引 <c>0</c>）。
    /// </summary>
    /// <remarks>默认对应阈值 <c>0.65</c>。</remarks>
    public const int BandNotice = 1;

    /// <summary>
    /// 指示感知项处于第 2 档（紧迫档 Urgent）的一基档位等级常量（值为 <c>2</c>，对应零基索引 <c>1</c>）。
    /// </summary>
    /// <remarks>默认对应阈值 <c>0.80</c>。</remarks>
    public const int BandUrgent = 2;

    /// <summary>
    /// 指示感知项处于第 3 档（危急档 Critical）的一基档位等级常量（值为 <c>3</c>，对应零基索引 <c>2</c>）。
    /// </summary>
    /// <remarks>默认对应阈值 <c>0.92</c>。</remarks>
    public const int BandCritical = 3;

    /// <summary>
    /// <see cref="KernelTopics.UrgencyCrossed"/> 事件载荷中存储感知指标完整键名（<see cref="string"/>）的标准键常量。
    /// </summary>
    /// <remarks>键名固定为 <c>"metric_key"</c>。</remarks>
    public const string MetricKeyPayloadKey = "metric_key";

    /// <summary>
    /// <see cref="KernelTopics.UrgencyCrossed"/> 事件载荷中存储源插件命名空间字符串（<see cref="string"/>）的标准键常量。
    /// </summary>
    /// <remarks>键名固定为 <c>"source_ns"</c>。</remarks>
    public const string SourceNamespacePayloadKey = "source_ns";

    /// <summary>
    /// <see cref="KernelTopics.UrgencyCrossed"/> 事件载荷中存储马斯洛需求层级（<see cref="UrgencyTier"/>）的标准键常量。
    /// </summary>
    /// <remarks>键名固定为 <c>"tier"</c>。</remarks>
    public const string TierPayloadKey = "tier";

    /// <summary>
    /// <see cref="KernelTopics.UrgencyCrossed"/> 事件载荷中存储插件原始紧迫度（<see cref="double"/>）的标准键常量。
    /// </summary>
    /// <remarks>键名固定为 <c>"raw_urgency"</c>。</remarks>
    public const string RawUrgencyPayloadKey = "raw_urgency";

    /// <summary>
    /// <see cref="KernelTopics.UrgencyCrossed"/> 事件载荷中存储校准后有效紧迫度（<see cref="double"/>）的标准键常量。
    /// </summary>
    /// <remarks>键名固定为 <c>"effective_urgency"</c>。</remarks>
    public const string EffectiveUrgencyPayloadKey = "effective_urgency";

    /// <summary>
    /// <see cref="KernelTopics.UrgencyCrossed"/> 事件载荷中存储触发档位一基等级（<see cref="int"/>：<c>1..N</c>）的标准键常量。
    /// </summary>
    /// <remarks>键名固定为 <c>"band_level"</c>（例如 <c>1=Notice, 2=Urgent, 3=Critical</c>）。</remarks>
    public const string BandLevelPayloadKey = "band_level";

    /// <summary>
    /// <see cref="KernelTopics.UrgencyCrossed"/> 事件载荷中存储触发档位标识名称（<see cref="string"/>）的标准键常量。
    /// </summary>
    /// <remarks>键名固定为 <c>"band_name"</c>。</remarks>
    public const string BandNamePayloadKey = "band_name";

    /// <summary>
    /// 用于消除十进制浮点数减法（如 <c>0.65 - 0.05</c> 与字面量 <c>0.60</c>）IEEE-754 尾数舍入残差的极小比较容差。
    /// </summary>
    private const double FloatingPointEpsilon = 1e-12;

    /// <summary>
    /// 模拟世界统一时钟真值源，用于计算同档位静默冷却流逝时长并打标生成事件时间戳。
    /// </summary>
    private readonly ISimulationClock _clock;

    /// <summary>
    /// 马斯洛五级需求上限校准器，用于将插件原始紧迫度转化为受控有效紧迫度。
    /// </summary>
    private readonly UrgencyCalibrator _calibrator;

    /// <summary>
    /// 微内核盲盒事实广播事件总线，用于向外投递 <see cref="KernelTopics.UrgencyCrossed"/> 软唤醒候选事件。
    /// </summary>
    private readonly IFactEventBus _eventBus;

    /// <summary>
    /// 按阈值严格升序排列的只读水位档规则表（索引 <c>0..N-1</c>）。
    /// </summary>
    private readonly UrgencyBandRule[] _bands;

    /// <summary>
    /// 施密特触发器向下解除档位锁存所需的回差裕量（区间 <c>[0.0, 1.0]</c>）。
    /// </summary>
    private readonly double _hysteresisMargin;

    /// <summary>
    /// 生效的标准监控选项快照（当通过自定义规则构造时反映对应的回差与首尾档参数）。
    /// </summary>
    private readonly SchmittMonitorOptions _options;

    /// <summary>
    /// 保护 <see cref="_metricStates"/> 字典读写及单指标状态跃迁原子性的同步互斥锁（锁内严禁执行异步等待）。
    /// </summary>
    private readonly object _stateLock = new();

    /// <summary>
    /// 按规范化指标键名（如 <c>"health.hunger"</c>）维护的施密特触发器运行状态表。
    /// </summary>
    private readonly Dictionary<string, MetricTrackState> _metricStates = new(StringComparer.Ordinal);

    /// <summary>
    /// 使用模拟时钟、紧迫度校准器、事实事件总线及可选标准三档配置初始化 <see cref="SchmittUrgencyMonitor"/> 实例。
    /// </summary>
    /// <remarks>
    /// 构造阶段自动核验 <paramref name="options"/> 中的三级水位严格递增不变式与回差合法性。
    /// </remarks>
    /// <param name="clock">模拟世界时钟接口实例。</param>
    /// <param name="calibrator">马斯洛需求上限紧迫度校准器实例。</param>
    /// <param name="eventBus">盲盒事实广播事件总线实例。</param>
    /// <param name="options">可选施密特水位与冷却配置；若为 <see langword="null"/> 则采用标准默认三档参数。</param>
    /// <exception cref="ArgumentNullException">当 <paramref name="clock"/>、<paramref name="calibrator"/> 或 <paramref name="eventBus"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="options"/> 内部阈值或冷却时长不满足合法约束时抛出。</exception>
    public SchmittUrgencyMonitor(
        ISimulationClock clock,
        UrgencyCalibrator calibrator,
        IFactEventBus eventBus,
        SchmittMonitorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(calibrator);
        ArgumentNullException.ThrowIfNull(eventBus);

        var resolvedOptions = options ?? new SchmittMonitorOptions();
        var rules = resolvedOptions.ToBandRules();

        _clock = clock;
        _calibrator = calibrator;
        _eventBus = eventBus;
        _options = resolvedOptions;
        _bands = [.. rules];
        _hysteresisMargin = resolvedOptions.HysteresisMargin;
    }

    /// <summary>
    /// 使用模拟时钟、紧迫度校准器、事实事件总线、自定义水位带规则集合及指定迟滞回差初始化 <see cref="SchmittUrgencyMonitor"/> 实例。
    /// </summary>
    /// <remarks>
    /// 若 <paramref name="customBands"/> 为 <see langword="null"/> 则退回默认三档规则；传入非空集合时必须至少包含 1 档且按 <see cref="UrgencyBandRule.Threshold"/> 严格升序排列。
    /// </remarks>
    /// <param name="clock">模拟世界时钟接口实例。</param>
    /// <param name="calibrator">马斯洛需求上限紧迫度校准器实例。</param>
    /// <param name="eventBus">盲盒事实广播事件总线实例。</param>
    /// <param name="customBands">自定义升序水位带规则列表；若为 <see langword="null"/> 则采用内置三档默认规则。</param>
    /// <param name="hysteresisMargin">向下退档复位的施密特迟滞回差（默认 <c>0.05</c>，区间 <c>[0.0, 1.0]</c>）。</param>
    /// <exception cref="ArgumentNullException">当 <paramref name="clock"/>、<paramref name="calibrator"/> 或 <paramref name="eventBus"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentException">当 <paramref name="customBands"/> 为空集合或阈值未严格升序排列时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="hysteresisMargin"/> 越界时抛出。</exception>
    public SchmittUrgencyMonitor(
        ISimulationClock clock,
        UrgencyCalibrator calibrator,
        IFactEventBus eventBus,
        IReadOnlyList<UrgencyBandRule>? customBands,
        double hysteresisMargin = 0.05)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(calibrator);
        ArgumentNullException.ThrowIfNull(eventBus);

        if (double.IsNaN(hysteresisMargin) || double.IsInfinity(hysteresisMargin) || hysteresisMargin < 0.0 || hysteresisMargin > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(hysteresisMargin), hysteresisMargin, "施密特迟滞回差必须位于闭区间 [0.0, 1.0] 内。");
        }

        UrgencyBandRule[] resolvedBands;
        if (customBands is null)
        {
            var defaultOptions = new SchmittMonitorOptions { HysteresisMargin = hysteresisMargin };
            resolvedBands = [.. defaultOptions.ToBandRules()];
            _options = defaultOptions;
        }
        else
        {
            if (customBands.Count == 0)
            {
                throw new ArgumentException("自定义紧迫度水位带列表不能为空集合。", nameof(customBands));
            }

            resolvedBands = new UrgencyBandRule[customBands.Count];
            for (var i = 0; i < customBands.Count; i++)
            {
                var rule = customBands[i] ?? throw new ArgumentException("自定义水位带列表中不能包含 null 元素。", nameof(customBands));
                if (i > 0 && rule.Threshold <= resolvedBands[i - 1].Threshold)
                {
                    throw new ArgumentException(
                        $"自定义紧迫度水位带必须按阈值严格升序排列：第 {i} 档 '{rule.BandName}' ({rule.Threshold}) 未大于前一档 '{resolvedBands[i - 1].BandName}' ({resolvedBands[i - 1].Threshold})。",
                        nameof(customBands));
                }

                resolvedBands[i] = rule;
            }

            _options = new SchmittMonitorOptions { HysteresisMargin = Math.Min(hysteresisMargin, 0.65) };
        }

        _clock = clock;
        _calibrator = calibrator;
        _eventBus = eventBus;
        _bands = resolvedBands;
        _hysteresisMargin = hysteresisMargin;
    }

    /// <summary>
    /// 当前监测器绑定生效的只读施密特监控选项配置快照。
    /// </summary>
    /// <remarks>构造后不可变，支持多线程无锁读取。</remarks>
    public SchmittMonitorOptions Options => _options;

    /// <summary>
    /// 当前监测器生效的全部水位带规则列表（按阈值升序排列）。
    /// </summary>
    /// <remarks>构造后只读，索引 <c>0..Count-1</c> 与 <see cref="GetActiveBandIndex"/> 返回值一一对应。</remarks>
    public IReadOnlyList<UrgencyBandRule> Bands => _bands;

    /// <summary>
    /// 当前监测器生效的向下退档迟滞回差裕量。
    /// </summary>
    /// <remarks>指标有效紧迫度须降至 <c>Threshold - HysteresisMargin</c> 及以下方可退出对应激活档位。</remarks>
    public double HysteresisMargin => _hysteresisMargin;

    /// <summary>
    /// 当前监测器用于换算有效紧迫度的马斯洛需求上限校准器实例。
    /// </summary>
    /// <remarks>构造后引用恒定，支持跨线程安全访问。</remarks>
    public UrgencyCalibrator Calibrator => _calibrator;

    /// <summary>
    /// 查询指定感知指标当前激活的水位带零基索引（未激活任何档位时返回 <c>-1</c>，激活时返回 <c>0..Bands.Count-1</c>）。
    /// </summary>
    /// <remarks>内部通过同步锁线程安全查询，常用于精细化验证施密特跨带与迟滞锁存状态。</remarks>
    /// <param name="metricKey">感知指标完整键名（如 <c>"health.hunger"</c>）。</param>
    /// <returns>当前激活的水位带零基下标；处于静默安全区时返回 <c>-1</c>。</returns>
    public int GetActiveBandIndex(string metricKey)
    {
        if (string.IsNullOrWhiteSpace(metricKey))
        {
            return -1;
        }

        lock (_stateLock)
        {
            return _metricStates.TryGetValue(metricKey.Trim(), out var state)
                ? state.ActiveBandIndex
                : -1;
        }
    }

    /// <summary>
    /// 查询指定感知指标键当前驻留的最高激活档位一基编码（<c>0=无, 1=Notice, 2=Urgent, 3=Critical</c>）。
    /// </summary>
    /// <remarks>等价于 <c>GetActiveBandIndex(metricKey) + 1</c>，与事件载荷中的 <c>band_level</c> 编码体系严格一致。</remarks>
    /// <param name="metricKey">感知指标完整键名。</param>
    /// <returns>当前所处的一基水位档位整数编码（未激活时返回 <see cref="BandNone"/> 即 <c>0</c>）。</returns>
    public int GetCurrentBandLevel(string metricKey) => GetActiveBandIndex(metricKey) + 1;

    /// <summary>
    /// 查询指定感知指标键最近一次触发 <see cref="KernelTopics.UrgencyCrossed"/> 事件时的模拟世界时间戳。
    /// </summary>
    /// <remarks>线程安全只读查询；若从未触发或已被重置则返回 <see langword="null"/>。</remarks>
    /// <param name="metricKey">感知指标完整键名。</param>
    /// <returns>最近一次触发时刻或 <see langword="null"/>。</returns>
    public DateTimeOffset? GetLastTriggeredSimTime(string metricKey)
    {
        if (string.IsNullOrWhiteSpace(metricKey))
        {
            return null;
        }

        lock (_stateLock)
        {
            return _metricStates.TryGetValue(metricKey.Trim(), out var state)
                ? state.LastTriggeredSimAt
                : null;
        }
    }

    /// <summary>
    /// 手动重置单个感知指标的施密特锁存档位与冷却计时状态（使其恢复至初始未激活状态 <c>-1</c>）。
    /// </summary>
    /// <remarks>例如当插件执行了瞬间清零类动作或测试重置单个指标时调用；线程安全。</remarks>
    /// <param name="metricKey">待重置的感知指标完整键名。</param>
    /// <returns>若原本存在跟踪记录并成功移除则返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    public bool ResetMetric(string metricKey)
    {
        if (string.IsNullOrWhiteSpace(metricKey))
        {
            return false;
        }

        lock (_stateLock)
        {
            return _metricStates.Remove(metricKey.Trim());
        }
    }

    /// <summary>
    /// 手动清除单个感知指标的施密特锁存档位与冷却计时记录（<see cref="ResetMetric"/> 的同义方法）。
    /// </summary>
    /// <remarks>保留与批量清理接口对称的命名形式，内部直接委派 <see cref="ResetMetric"/>。</remarks>
    /// <param name="metricKey">待重置的感知指标完整键名。</param>
    /// <returns>若成功移除原有跟踪状态则返回 <see langword="true"/>。</returns>
    public bool ResetMetricState(string metricKey) => ResetMetric(metricKey);

    /// <summary>
    /// 清空所有感知指标的施密特档位与冷却历史记录。
    /// </summary>
    /// <remarks>常用于全量快照恢复或测试套件重置；线程安全。</remarks>
    public void ResetAllStates()
    {
        lock (_stateLock)
        {
            _metricStates.Clear();
        }
    }

    /// <summary>
    /// 同步评估单条环境感知采样的施密特跨带、冷却与回差状态跃迁；若满足触发条件则构造并返回 <see cref="KernelTopics.UrgencyCrossed"/> 事件（不自动发布至总线）。
    /// </summary>
    /// <remarks>
    /// <para>分步判定逻辑：</para>
    /// <list type="number">
    ///   <item><description>校验 <c>sample.Source.OwnsTopic(sample.MetricKey)</c> 归属合法性，并用 <see cref="UrgencyCalibrator"/> 计算有效紧迫度 <c>u</c>；</description></item>
    ///   <item><description>在同步锁内检查当前激活档位是否满足 <c>u &lt;= T_k - HysteresisMargin</c>，若是则逐级向下退档复位；</description></item>
    ///   <item><description>合并退档后保留档位与当前静态命中档位，当发生向上跨带或驻留同档冷却期满时构造 <see cref="FactEvent"/> 返回，否则返回 <see langword="null"/>。</description></item>
    /// </list>
    /// </remarks>
    /// <param name="sample">待评估的单条环境感知采样数据。</param>
    /// <returns>满足越界或冷却重提醒条件时返回构造好的不可变 <see cref="FactEvent"/>；处于静默或冷却抑制期内时返回 <see langword="null"/>。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="sample"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentException">当 <see cref="PerceptionSample.Source"/> 未初始化或无权拥有 <see cref="PerceptionSample.MetricKey"/> 前缀时抛出。</exception>
    public FactEvent? Evaluate(PerceptionSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);

        if (!sample.Source.IsValid || !sample.Source.OwnsTopic(sample.MetricKey))
        {
            throw new ArgumentException(
                $"感知指标命名空间越权：源命名空间 '{sample.Source}' 无权上报指标 '{sample.MetricKey}'（指标键必须以 '{sample.Source}.' 开头）。",
                nameof(sample));
        }

        var effectiveUrgency = _calibrator.Calibrate(sample.Source, sample.Tier, sample.RawUrgency);
        var normalizedMetricKey = sample.MetricKey.Trim();
        return EvaluateSingleSampleUnderLock(sample, normalizedMetricKey, effectiveUrgency);
    }

    /// <summary>
    /// 评估单条环境感知采样，并在满足越界或冷却重提醒条件时自动向 <see cref="IFactEventBus"/> 异步广播生成的 <see cref="KernelTopics.UrgencyCrossed"/> 事件。
    /// </summary>
    /// <remarks>先在锁内完成纯内存状态演进，释放锁后再异步调用总线广播，杜绝重入死锁。</remarks>
    /// <param name="sample">待评估并可能发布告警的感知采样记录。</param>
    /// <param name="ct">异步取消令牌。</param>
    /// <returns>若触发并成功发布则返回该 <see cref="FactEvent"/>，否则返回 <see langword="null"/>。</returns>
    public async Task<FactEvent?> EvaluateAndPublishAsync(
        PerceptionSample sample,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var crossedEvent = Evaluate(sample);
        if (crossedEvent is not null)
        {
            await _eventBus.PublishAsync(crossedEvent, ct).ConfigureAwait(false);
        }

        return crossedEvent;
    }

    /// <summary>
    /// 批量评估一组环境感知采样数据，对向上跨带或超过同档冷却期的指标生成并广播 <see cref="KernelTopics.UrgencyCrossed"/> 事实事件。
    /// </summary>
    /// <remarks>
    /// <para>分步处理流程：</para>
    /// <list type="number">
    ///   <item><description>逐条校验 <c>sample.Source.OwnsTopic(sample.MetricKey)</c>，阻止跨命名空间越权上报；</description></item>
    ///   <item><description>调用 <see cref="UrgencyCalibrator"/> 计算受马斯洛层级上限与命名空间权重约束的有效紧迫度 <c>u</c>；</description></item>
    ///   <item><description>在轻量同步锁内执行施密特迟滞退档（当 <c>u &lt;= T_k - HysteresisMargin</c> 时逐级退档）与正向跨带/冷却期满判定，原子更新指标状态并构造不可变 <see cref="FactEvent"/>；</description></item>
    ///   <item><description>释放内部状态锁后，异步调用 <see cref="IFactEventBus.PublishAsync"/> 投递事件，并将本批次全部实际触发的事件列表汇总返回。</description></item>
    /// </list>
    /// </remarks>
    /// <param name="samples">待评估的感知采样输入序列。</param>
    /// <param name="ct">异步取消令牌。</param>
    /// <returns>本次评估中实际跨越阈值或冷却到期而发布的所有 <see cref="KernelTopics.UrgencyCrossed"/> 事件只读列表。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="samples"/> 或其内部任一元素为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentException">当任一采样的 <see cref="PerceptionSample.Source"/> 未初始化或无权拥有 <see cref="PerceptionSample.MetricKey"/> 前缀时抛出。</exception>
    public async Task<IReadOnlyList<FactEvent>> EvaluateSamplesAsync(
        IEnumerable<PerceptionSample> samples,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ct.ThrowIfCancellationRequested();

        List<FactEvent>? triggeredEvents = null;

        foreach (var sample in samples)
        {
            ct.ThrowIfCancellationRequested();

            if (sample is null)
            {
                throw new ArgumentNullException(nameof(samples), "感知采样序列中不能包含 null 元素。");
            }

            var crossedEvent = Evaluate(sample);
            if (crossedEvent is not null)
            {
                await _eventBus.PublishAsync(crossedEvent, ct).ConfigureAwait(false);
                triggeredEvents ??= [];
                triggeredEvents.Add(crossedEvent);
            }
        }

        return triggeredEvents is null ? [] : triggeredEvents;
    }

    /// <summary>
    /// 在内部同步锁保护下对单条已校验采样执行施密特迟滞退档、目标档位锁存与冷却期判定，必要时构造越界事件。
    /// </summary>
    /// <param name="sample">原始感知采样对象。</param>
    /// <param name="normalizedMetricKey">已去除首尾空白的规范化指标键。</param>
    /// <param name="effectiveUrgency">经校准后的有效紧迫度 <c>u</c>。</param>
    /// <returns>若满足向上跨带或同档冷却到期条件则返回新建的 <see cref="FactEvent"/>，否则返回 <see langword="null"/>。</returns>
    private FactEvent? EvaluateSingleSampleUnderLock(
        PerceptionSample sample,
        string normalizedMetricKey,
        double effectiveUrgency)
    {
        lock (_stateLock)
        {
            var now = _clock.Now;
            if (!_metricStates.TryGetValue(normalizedMetricKey, out var state))
            {
                state = new MetricTrackState();
                _metricStates[normalizedMetricKey] = state;
            }

            // 步骤 1：回落复位判定——若当前档位 k 的阈值 T_k 满足 u <= T_k - HysteresisMargin，则逐级向下退档复位
            var retainedBandIdx = state.ActiveBandIndex;
            while (retainedBandIdx >= 0 &&
                   effectiveUrgency <= (_bands[retainedBandIdx].Threshold - _hysteresisMargin) + FloatingPointEpsilon)
            {
                retainedBandIdx--;
            }

            // 步骤 2：计算当前数值静态命中的最高档位下标，并与迟滞锁存后的保留档位取较大值
            var staticBandIdx = ComputeStaticBandIndex(effectiveUrgency);
            var targetBandIdx = Math.Max(retainedBandIdx, staticBandIdx);

            // 步骤 3：触发判定——目标档位高于退档后保留档位（向上跨带），或处于同一激活档位且冷却时长已满
            var isUpwardCross = targetBandIdx > retainedBandIdx;
            var isCooldownElapsed = targetBandIdx >= 0 &&
                                    state.LastTriggeredSimAt.HasValue &&
                                    (now - state.LastTriggeredSimAt.Value) >= _bands[targetBandIdx].Cooldown;
            var shouldTrigger = targetBandIdx >= 0 && (isUpwardCross || isCooldownElapsed);

            state.ActiveBandIndex = targetBandIdx;
            if (!shouldTrigger)
            {
                return null;
            }

            state.LastTriggeredSimAt = now;
            var bandRule = _bands[targetBandIdx];
            var oneBasedBandLevel = targetBandIdx + 1;

            var payload = new Dictionary<string, object?>(7, StringComparer.Ordinal)
            {
                [MetricKeyPayloadKey] = normalizedMetricKey,
                [SourceNamespacePayloadKey] = sample.Source.Value,
                [TierPayloadKey] = sample.Tier,
                [RawUrgencyPayloadKey] = sample.RawUrgency,
                [EffectiveUrgencyPayloadKey] = effectiveUrgency,
                [BandLevelPayloadKey] = oneBasedBandLevel,
                [BandNamePayloadKey] = bandRule.BandName
            };

            return new FactEvent(
                source: NamespaceId.Kernel,
                topic: KernelTopics.UrgencyCrossed,
                simTime: now,
                wakeupLevel: WakeupLevel.SoftWakeup,
                urgency: effectiveUrgency,
                isVisibleToAi: true,
                aiSummary: sample.SomaticCue,
                payload: payload);
        }
    }

    /// <summary>
    /// 根据无记忆静态阈值逆序查找给定有效紧迫度直接命中的最高水位档零基下标（未命中任何档位时返回 <c>-1</c>）。
    /// </summary>
    /// <param name="effectiveUrgency">校准后的有效紧迫度分值。</param>
    /// <returns>静态命中的最高档位下标（<c>-1..Bands.Count-1</c>）。</returns>
    private int ComputeStaticBandIndex(double effectiveUrgency)
    {
        for (var i = _bands.Length - 1; i >= 0; i--)
        {
            if (effectiveUrgency >= _bands[i].Threshold)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// 记录单个感知指标在监测器内部的施密特锁存档位零基索引与最近一次触发模拟时刻的可变状态槽。
    /// 仅允许在持有外层 <see cref="_stateLock"/> 锁期间读写。
    /// </summary>
    private sealed class MetricTrackState
    {
        /// <summary>
        /// 当前驻留的最高激活档位零基索引（<c>-1</c> 表示未激活任何档位，<c>0..N-1</c> 对应各档位）。
        /// </summary>
        public int ActiveBandIndex { get; set; } = -1;

        /// <summary>
        /// 最近一次发出 <see cref="KernelTopics.UrgencyCrossed"/> 事件时的模拟世界时间；从未触发时为 <see langword="null"/>。
        /// </summary>
        public DateTimeOffset? LastTriggeredSimAt { get; set; }
    }
}
