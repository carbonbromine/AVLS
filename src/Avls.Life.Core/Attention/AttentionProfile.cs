// ============================================================================
// 模块分层：A2b - 注意力标定配置与规则 (Avls.Life.Core.Attention)
// 文件职责：以精确 decimal 定义可版本化的 Q/B/K 权重、限幅、迟滞与三层策略表。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Common;
using Avls.Life.Core.Activities;
using Avls.Life.Core.Perception;

namespace Avls.Life.Core.Attention;

/// <summary>三层执行路由档位；突破屏障不等同于立即调用外部认知服务。</summary>
public enum NeedDecisionTier
{
    /// <summary>前注意刷新：仅更新感知状态，不占注意或认知预算。</summary>
    PreAttentive,
    /// <summary>低成本注意选择：允许预授权维持、降级或条件恢复策略，不触发显式认知。</summary>
    AttentionSelection,
    /// <summary>显式认知：需要高层判断、目标调整或自然语言反应，受认知预算约束。</summary>
    ExplicitCognition
}

/// <summary>受控修饰器作用维度；不同效应不必混入同一屏障。</summary>
public enum AttentionModifierScope
{
    /// <summary>焦点维持屏障 B。</summary>
    Barrier,
    /// <summary>外源刺激响应增益 R_ext。</summary>
    ExternalResponsiveness,
    /// <summary>内源动机响应增益 R_int。</summary>
    InternalResponsiveness,
    /// <summary>执行控制目标容量偏移（整数 tick）。</summary>
    CapacityExecutive,
    /// <summary>视觉目标容量偏移（整数 tick）。</summary>
    CapacityVisual,
    /// <summary>听觉目标容量偏移（整数 tick）。</summary>
    CapacityAuditory,
    /// <summary>语言目标容量偏移（整数 tick）。</summary>
    CapacityVerbal,
    /// <summary>动作目标容量偏移（整数 tick）。</summary>
    CapacityMotor
}

/// <summary>受控局部强度档位到统一 0..1 标尺的映射，不向内容插件暴露任意全局分值。</summary>
public static class StimulusIntensityScale
{
    /// <summary>按官方基准表将局部强度档位映射为精确小数。</summary>
    /// <param name="intensity">受控局部强度档位。</param>
    /// <returns>0.00 至 1.00 之间的精确小数。</returns>
    /// <exception cref="ArgumentOutOfRangeException">强度枚举值未定义。</exception>
    public static decimal ToDecimal(StimulusIntensity intensity) => intensity switch
    {
        StimulusIntensity.None => 0.00m,
        StimulusIntensity.Low => 0.20m,
        StimulusIntensity.Medium => 0.50m,
        StimulusIntensity.High => 0.80m,
        StimulusIntensity.Severe => 1.00m,
        _ => throw new ArgumentOutOfRangeException(nameof(intensity), intensity, "未定义的刺激强度档位。")
    };
}

/// <summary>由官方核心注册的刺激评分与决策层级规则；业务上报载荷不得覆盖。</summary>
public sealed record StimulusScoringRule
{
    /// <summary>匹配的宿主绑定来源命名空间。</summary>
    public NamespaceId Source { get; }
    /// <summary>匹配的刺激种类。</summary>
    public StimulusKind Kind { get; }
    /// <summary>可选模态精确匹配键；为空时作为该来源与种类的默认规则。</summary>
    public string? Modality { get; }
    /// <summary>无时限时采用的基础时间紧迫性 U（0..1）。</summary>
    public decimal BaseUrgency { get; }
    /// <summary>目标相关性 Rel（0..1）。</summary>
    public decimal Relevance { get; }
    /// <summary>个体吸引力 Attr（0..1）。</summary>
    public decimal Attraction { get; }
    /// <summary>新颖度 N（0..1）。</summary>
    public decimal Novelty { get; }
    /// <summary>基础习惯化抑制 H（0..1）。</summary>
    public decimal BaseHabituation { get; }
    /// <summary>是否与当前目标直接相关；相关刺激在有焦点时使用较低切换成本。</summary>
    public bool IsGoalRelated { get; }
    /// <summary>可选自定义切换成本 K（0..1）。</summary>
    public decimal? SwitchCostOverride { get; }
    /// <summary>是否属于核心授权的可信紧急通道（绕过普通冷却、驻留与常规睡眠抑制，仍非硬能力丧失）。</summary>
    public bool TrustedUrgentBypass { get; }
    /// <summary>该类刺激满足竞争资格后的三层执行层级。</summary>
    public NeedDecisionTier DecisionTier { get; }

    /// <summary>构造并校验一条核心刺激评分规则。</summary>
    /// <param name="source">有效非内核来源命名空间。</param>
    /// <param name="kind">已定义的刺激种类（不含 Internal）。</param>
    /// <param name="modality">可选精确模态键。</param>
    /// <param name="baseUrgency">基础紧迫性 0..1。</param>
    /// <param name="relevance">目标相关性 0..1。</param>
    /// <param name="attraction">个体吸引力 0..1。</param>
    /// <param name="novelty">新颖度 0..1。</param>
    /// <param name="baseHabituation">基础习惯化 0..1。</param>
    /// <param name="isGoalRelated">是否目标相关。</param>
    /// <param name="switchCostOverride">可选切换成本覆盖 0..1。</param>
    /// <param name="trustedUrgentBypass">是否为可信紧急绕行通道。</param>
    /// <param name="decisionTier">三层执行档位。</param>
    public StimulusScoringRule(
        NamespaceId source,
        StimulusKind kind,
        string? modality = null,
        decimal baseUrgency = 0.00m,
        decimal relevance = 0.20m,
        decimal attraction = 0.20m,
        decimal novelty = 0.20m,
        decimal baseHabituation = 0.00m,
        bool isGoalRelated = false,
        decimal? switchCostOverride = null,
        bool trustedUrgentBypass = false,
        NeedDecisionTier decisionTier = NeedDecisionTier.ExplicitCognition)
    {
        if (!source.IsValid || source.IsKernel)
            throw new ArgumentException("规则来源无效或为保留值。", nameof(source));
        if (!Enum.IsDefined(kind) || kind == StimulusKind.Internal)
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "外部刺激规则不支持该种类。");
        if (!Enum.IsDefined(decisionTier))
            throw new ArgumentOutOfRangeException(nameof(decisionTier));
        if (modality is not null && (string.IsNullOrWhiteSpace(modality) || modality.Length > 64 || modality != modality.Trim() || modality.Any(char.IsControl)))
            throw new ArgumentException("模态键格式非法。", nameof(modality));

        Source = source;
        Kind = kind;
        Modality = modality;
        BaseUrgency = AttentionMath.Unit(baseUrgency, nameof(baseUrgency));
        Relevance = AttentionMath.Unit(relevance, nameof(relevance));
        Attraction = AttentionMath.Unit(attraction, nameof(attraction));
        Novelty = AttentionMath.Unit(novelty, nameof(novelty));
        BaseHabituation = AttentionMath.Unit(baseHabituation, nameof(baseHabituation));
        IsGoalRelated = isGoalRelated;
        SwitchCostOverride = switchCostOverride is { } cost ? AttentionMath.Unit(cost, nameof(switchCostOverride)) : null;
        TrustedUrgentBypass = trustedUrgentBypass;
        DecisionTier = decisionTier;
    }
}

/// <summary>可版本化的注意力动态竞争配置；默认值仅为可替换 MVP 原型，非人体实验常数。</summary>
public sealed record AttentionProfile
{
    /// <summary>MVP 原型默认配置（权重 0.30/0.25/0.20/0.15/0.10，w_h=0.15，b0=0.10，h=0.05）。</summary>
    public static AttentionProfile Default { get; } = new();

    /// <summary>配置版本标识，用于回放与可解释诊断。</summary>
    public string Version { get; }
    /// <summary>时间紧迫性权重 w_u。</summary>
    public decimal UrgencyWeight { get; }
    /// <summary>感知显著性权重 w_s。</summary>
    public decimal SalienceWeight { get; }
    /// <summary>目标相关性权重 w_r。</summary>
    public decimal RelevanceWeight { get; }
    /// <summary>个体吸引力权重 w_a。</summary>
    public decimal AttractionWeight { get; }
    /// <summary>新颖度权重 w_n。</summary>
    public decimal NoveltyWeight { get; }
    /// <summary>习惯化抑制权重 w_h。</summary>
    public decimal HabituationWeight { get; }

    /// <summary>缺失紧迫性时的显式默认值（不做权重重归一）。</summary>
    public decimal DefaultUrgency { get; }
    /// <summary>缺失相关性时的显式默认值。</summary>
    public decimal DefaultRelevance { get; }
    /// <summary>缺失吸引力时的显式默认值。</summary>
    public decimal DefaultAttraction { get; }
    /// <summary>缺失新颖度时的显式默认值。</summary>
    public decimal DefaultNovelty { get; }
    /// <summary>缺失习惯化时的显式默认值。</summary>
    public decimal DefaultHabituation { get; }

    /// <summary>有焦点时的基础屏障 b0。</summary>
    public decimal FocusedBaseBarrier { get; }
    /// <summary>投入度 E 对屏障的系数 bE。</summary>
    public decimal EngagementWeight { get; }
    /// <summary>稳定性 G 对屏障的系数 bG。</summary>
    public decimal StabilityWeight { get; }
    /// <summary>疲劳 F 对屏障的削弱系数 bF。</summary>
    public decimal FatigueBarrierWeight { get; }
    /// <summary>有焦点屏障下限。</summary>
    public decimal BarrierFloor { get; }
    /// <summary>有焦点屏障上限。</summary>
    public decimal BarrierCeiling { get; }

    /// <summary>空闲无前景时的基础屏障（独立于有焦点屏障，无固定 .65 死区）。</summary>
    public decimal IdleBaseBarrier { get; }
    /// <summary>空闲屏障下限。</summary>
    public decimal IdleBarrierFloor { get; }
    /// <summary>空闲屏障上限。</summary>
    public decimal IdleBarrierCeiling { get; }

    /// <summary>单一疲劳输入对外源响应增益的衰减斜率。</summary>
    public decimal FatigueResponsivenessSlope { get; }
    /// <summary>外源响应增益下限。</summary>
    public decimal MinExternalResponsiveness { get; }
    /// <summary>内源动机基础响应增益（独立于外源困倦衰减）。</summary>
    public decimal InternalResponsiveness { get; }
    /// <summary>内源响应增益下限。</summary>
    public decimal MinInternalResponsiveness { get; }

    /// <summary>单来源在非容量维度上的修饰净额上限。</summary>
    public decimal MaxModifierPerSource { get; }
    /// <summary>屏障修饰总和限幅（正负对称）。</summary>
    public decimal MaxTotalBarrierModifier { get; }
    /// <summary>响应增益修饰总和限幅（正负对称）。</summary>
    public decimal MaxTotalResponsivenessModifier { get; }
    /// <summary>单来源在单一容量维度上的最大绝对偏移。</summary>
    public int MaxCapacityModifierPerSource { get; }
    /// <summary>单一容量维度的修饰总和最大绝对偏移。</summary>
    public int MaxTotalCapacityModifier { get; }
    /// <summary>每个修饰器来源最多同时持有的修饰器条数。</summary>
    public int MaxModifiersPerSource { get; }

    /// <summary>迟滞退出余量 h；已竞争候选保持至 D &lt; -h。</summary>
    public decimal HysteresisMargin { get; }
    /// <summary>有焦点且非目标相关刺激的默认切换成本 K。</summary>
    public decimal DefaultSwitchCost { get; }
    /// <summary>有焦点且目标相关刺激的切换成本。</summary>
    public decimal RelatedSwitchCost { get; }
    /// <summary>空闲无焦点时的切换成本。</summary>
    public decimal IdleSwitchCost { get; }

    /// <summary>最短焦点驻留时长；可信紧急与目标相关刺激不受此限。</summary>
    public TimeSpan MinFocusDwell { get; }
    /// <summary>同一候选的默认冷却时长。</summary>
    public TimeSpan DefaultCooldown { get; }
    /// <summary>无外部事件时两次自主内部认知机会的最低逻辑间隔。</summary>
    public TimeSpan InternalOpportunityInterval { get; }
    /// <summary>义务/带时限刺激的紧迫性线性攀升窗口。</summary>
    public TimeSpan UrgencyHorizon { get; }
    /// <summary>滑动认知预算统计窗口。</summary>
    public TimeSpan BudgetWindow { get; }

    /// <summary>单轮最多选中的候选条数。</summary>
    public int MaxCandidatesPerRound { get; }
    /// <summary>单来源单轮最多选中的候选条数（防低分通知靠数量刷屏）。</summary>
    public int MaxPerSourcePerRound { get; }
    /// <summary>滑动窗口内允许的显式认知请求预算上限。</summary>
    public int MaxCognitionRequestsPerWindow { get; }
    /// <summary>同时保有的最大活跃内部动机条数。</summary>
    public int MaxActiveMotivations { get; }
    /// <summary>满疲劳（F=1）对各注意力维度的派生容量降幅（0..100）。</summary>
    public ImmutableDictionary<LifeAttentionDimension, int> FatigueCapacityDrop { get; }

    /// <summary>构造并严格校验一套注意力竞争配置。</summary>
    public AttentionProfile(
        string version = "mvp-v1",
        decimal urgencyWeight = 0.30m,
        decimal salienceWeight = 0.25m,
        decimal relevanceWeight = 0.20m,
        decimal attractionWeight = 0.15m,
        decimal noveltyWeight = 0.10m,
        decimal habituationWeight = 0.15m,
        decimal defaultUrgency = 0.00m,
        decimal defaultRelevance = 0.00m,
        decimal defaultAttraction = 0.00m,
        decimal defaultNovelty = 0.00m,
        decimal defaultHabituation = 0.00m,
        decimal focusedBaseBarrier = 0.10m,
        decimal engagementWeight = 0.35m,
        decimal stabilityWeight = 0.25m,
        decimal fatigueBarrierWeight = 0.20m,
        decimal barrierFloor = 0.00m,
        decimal barrierCeiling = 0.95m,
        decimal idleBaseBarrier = 0.05m,
        decimal idleBarrierFloor = 0.00m,
        decimal idleBarrierCeiling = 0.40m,
        decimal fatigueResponsivenessSlope = 0.70m,
        decimal minExternalResponsiveness = 0.15m,
        decimal internalResponsiveness = 1.00m,
        decimal minInternalResponsiveness = 0.20m,
        decimal maxModifierPerSource = 0.15m,
        decimal maxTotalBarrierModifier = 0.20m,
        decimal maxTotalResponsivenessModifier = 0.20m,
        int maxCapacityModifierPerSource = 25,
        int maxTotalCapacityModifier = 40,
        int maxModifiersPerSource = 16,
        decimal hysteresisMargin = 0.05m,
        decimal defaultSwitchCost = 0.06m,
        decimal relatedSwitchCost = 0.00m,
        decimal idleSwitchCost = 0.00m,
        TimeSpan? minFocusDwell = null,
        TimeSpan? defaultCooldown = null,
        TimeSpan? internalOpportunityInterval = null,
        TimeSpan? urgencyHorizon = null,
        TimeSpan? budgetWindow = null,
        int maxCandidatesPerRound = 4,
        int maxPerSourcePerRound = 2,
        int maxCognitionRequestsPerWindow = 6,
        int maxActiveMotivations = 32,
        IReadOnlyDictionary<LifeAttentionDimension, int>? fatigueCapacityDrop = null)
    {
        if (string.IsNullOrWhiteSpace(version) || version.Length > 64 || version != version.Trim() || version.Any(char.IsControl))
            throw new ArgumentException("配置版本标识非法。", nameof(version));

        UrgencyWeight = AttentionMath.Unit(urgencyWeight, nameof(urgencyWeight));
        SalienceWeight = AttentionMath.Unit(salienceWeight, nameof(salienceWeight));
        RelevanceWeight = AttentionMath.Unit(relevanceWeight, nameof(relevanceWeight));
        AttractionWeight = AttentionMath.Unit(attractionWeight, nameof(attractionWeight));
        NoveltyWeight = AttentionMath.Unit(noveltyWeight, nameof(noveltyWeight));
        if (UrgencyWeight + SalienceWeight + RelevanceWeight + AttractionWeight + NoveltyWeight != 1.00m)
            throw new ArgumentException("Q 的五个正向权重之和必须精确等于 1。");
        HabituationWeight = AttentionMath.Unit(habituationWeight, nameof(habituationWeight));

        DefaultUrgency = AttentionMath.Unit(defaultUrgency, nameof(defaultUrgency));
        DefaultRelevance = AttentionMath.Unit(defaultRelevance, nameof(defaultRelevance));
        DefaultAttraction = AttentionMath.Unit(defaultAttraction, nameof(defaultAttraction));
        DefaultNovelty = AttentionMath.Unit(defaultNovelty, nameof(defaultNovelty));
        DefaultHabituation = AttentionMath.Unit(defaultHabituation, nameof(defaultHabituation));

        FocusedBaseBarrier = AttentionMath.Unit(focusedBaseBarrier, nameof(focusedBaseBarrier));
        EngagementWeight = AttentionMath.Unit(engagementWeight, nameof(engagementWeight));
        StabilityWeight = AttentionMath.Unit(stabilityWeight, nameof(stabilityWeight));
        FatigueBarrierWeight = AttentionMath.Unit(fatigueBarrierWeight, nameof(fatigueBarrierWeight));
        BarrierFloor = AttentionMath.Unit(barrierFloor, nameof(barrierFloor));
        BarrierCeiling = AttentionMath.Unit(barrierCeiling, nameof(barrierCeiling));
        if (BarrierFloor > BarrierCeiling)
            throw new ArgumentException("有焦点屏障下限不得高于上限。");

        IdleBaseBarrier = AttentionMath.Unit(idleBaseBarrier, nameof(idleBaseBarrier));
        IdleBarrierFloor = AttentionMath.Unit(idleBarrierFloor, nameof(idleBarrierFloor));
        IdleBarrierCeiling = AttentionMath.Unit(idleBarrierCeiling, nameof(idleBarrierCeiling));
        if (IdleBarrierFloor > IdleBarrierCeiling)
            throw new ArgumentException("空闲屏障下限不得高于上限。");

        FatigueResponsivenessSlope = AttentionMath.Unit(fatigueResponsivenessSlope, nameof(fatigueResponsivenessSlope));
        MinExternalResponsiveness = AttentionMath.Unit(minExternalResponsiveness, nameof(minExternalResponsiveness));
        InternalResponsiveness = AttentionMath.Unit(internalResponsiveness, nameof(internalResponsiveness));
        MinInternalResponsiveness = AttentionMath.Unit(minInternalResponsiveness, nameof(minInternalResponsiveness));

        MaxModifierPerSource = AttentionMath.Unit(maxModifierPerSource, nameof(maxModifierPerSource));
        MaxTotalBarrierModifier = AttentionMath.Unit(maxTotalBarrierModifier, nameof(maxTotalBarrierModifier));
        MaxTotalResponsivenessModifier = AttentionMath.Unit(maxTotalResponsivenessModifier, nameof(maxTotalResponsivenessModifier));
        if (maxCapacityModifierPerSource is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(maxCapacityModifierPerSource));
        if (maxTotalCapacityModifier is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(maxTotalCapacityModifier));
        if (maxModifiersPerSource is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(maxModifiersPerSource));
        MaxCapacityModifierPerSource = maxCapacityModifierPerSource;
        MaxTotalCapacityModifier = maxTotalCapacityModifier;
        MaxModifiersPerSource = maxModifiersPerSource;

        HysteresisMargin = AttentionMath.Range(hysteresisMargin, 0.00m, 0.50m, nameof(hysteresisMargin));
        DefaultSwitchCost = AttentionMath.Unit(defaultSwitchCost, nameof(defaultSwitchCost));
        RelatedSwitchCost = AttentionMath.Unit(relatedSwitchCost, nameof(relatedSwitchCost));
        IdleSwitchCost = AttentionMath.Unit(idleSwitchCost, nameof(idleSwitchCost));

        MinFocusDwell = AttentionMath.NonNegative(minFocusDwell ?? TimeSpan.Zero, nameof(minFocusDwell));
        DefaultCooldown = AttentionMath.NonNegative(defaultCooldown ?? TimeSpan.Zero, nameof(defaultCooldown));
        InternalOpportunityInterval = AttentionMath.NonNegative(internalOpportunityInterval ?? TimeSpan.Zero, nameof(internalOpportunityInterval));
        UrgencyHorizon = AttentionMath.NonNegative(urgencyHorizon ?? TimeSpan.FromMinutes(30), nameof(urgencyHorizon));
        BudgetWindow = AttentionMath.NonNegative(budgetWindow ?? TimeSpan.FromHours(1), nameof(budgetWindow));

        if (maxCandidatesPerRound is < 1 or > 32)
            throw new ArgumentOutOfRangeException(nameof(maxCandidatesPerRound));
        if (maxPerSourcePerRound is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(maxPerSourcePerRound));
        if (maxCognitionRequestsPerWindow is < 1 or > 256)
            throw new ArgumentOutOfRangeException(nameof(maxCognitionRequestsPerWindow));
        if (maxActiveMotivations is < 1 or > 128)
            throw new ArgumentOutOfRangeException(nameof(maxActiveMotivations));

        Version = version;
        MaxCandidatesPerRound = maxCandidatesPerRound;
        MaxPerSourcePerRound = maxPerSourcePerRound;
        MaxCognitionRequestsPerWindow = maxCognitionRequestsPerWindow;
        MaxActiveMotivations = maxActiveMotivations;

        var builder = ImmutableDictionary.CreateBuilder<LifeAttentionDimension, int>();
        foreach (var dim in Enum.GetValues<LifeAttentionDimension>())
        {
            var drop = fatigueCapacityDrop is not null && fatigueCapacityDrop.TryGetValue(dim, out var v) ? v : DefaultDrop(dim);
            if (drop is < 0 or > 100)
                throw new ArgumentOutOfRangeException(nameof(fatigueCapacityDrop), drop, "疲劳容量降幅必须在 0..100 之间。");
            builder[dim] = drop;
        }
        FatigueCapacityDrop = builder.ToImmutable();
    }

    private static int DefaultDrop(LifeAttentionDimension dimension) => dimension switch
    {
        LifeAttentionDimension.Executive => 50,
        LifeAttentionDimension.Visual => 30,
        LifeAttentionDimension.Auditory => 20,
        LifeAttentionDimension.Verbal => 35,
        LifeAttentionDimension.Motor => 25,
        _ => 0
    };
}

internal static class AttentionMath
{
    internal static decimal Unit(decimal value, string name) => Range(value, 0.00m, 1.00m, name);

    internal static decimal Range(decimal value, decimal min, decimal max, string name)
    {
        if (value < min || value > max)
            throw new ArgumentOutOfRangeException(name, value, $"数值必须位于 [{min}, {max}] 范围内。");
        return value;
    }

    internal static decimal Clip(decimal value, decimal min, decimal max) =>
        value < min ? min : (value > max ? max : value);

    internal static TimeSpan NonNegative(TimeSpan value, string name)
    {
        if (value < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(name, value, "时长不得为负。");
        return value;
    }

    internal static string Key(string? value, int maxLength, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength || value != value.Trim() || value.Any(char.IsControl))
            throw new ArgumentException("标识不能为空、超长或包含控制字符。", name);
        return value;
    }
}
