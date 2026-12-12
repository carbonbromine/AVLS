// ============================================================================
// 模块分层：Test - K0 Foundation.Primitives 单元测试（Avls.Kernel.Tests.Foundation.Primitives）
// 文件职责：全面验证 K0 原语层的不可变值对象契约，涵盖 LogicalInstant、LogicalInterval（含 Int128 极值）、
//           Revision、NamespaceId、SymbolName、RuntimeId、OwnerId、WorkId、WorkOrderKey、
//           TransactionHandle 与 Unit 的边界、排序、溢出保护与作用域隔离语义。
// ============================================================================

using System.Globalization;
using Avls.Kernel.Foundation.Primitives;

namespace Avls.Kernel.Tests.Foundation.Primitives;

/// <summary>
/// 针对 <see cref="Avls.Kernel.Foundation.Primitives"/> 全量基础原语类型的确定性单元测试套件。
/// </summary>
/// <remarks>
/// 本测试类验证逻辑时间坐标与正区间、非负提交版本、纯 ASCII 符号文法、不可伪造作用域令牌与
/// 唯一所有者身份、防 ABA 工作身份、FIFO 排序键、非泛型事务窄标识及单位值类型的全部不变量。
/// </remarks>
public sealed class PrimitivesTests
{
    /// <summary>
    /// 验证 <see cref="LogicalInstant"/> 的原点等价性、加减平移、求差、关系比较与文化无关格式化。
    /// </summary>
    [Fact]
    public void LogicalInstant_ZeroArithmeticComparisonAndFormatting_ShouldBeDeterministic()
    {
        LogicalInstant defaultInstant = default;
        LogicalInstant zero = LogicalInstant.Zero;
        TimeSpan delta = TimeSpan.FromMinutes(15);

        LogicalInstant shifted = zero + delta;
        LogicalInstant restored = shifted - delta;
        TimeSpan observedSpan = shifted - zero;
        TimeSpan negativeSpan = zero - shifted;

        Assert.Equal(zero, defaultInstant);
        Assert.Equal(0L, zero.Ticks);
        Assert.Equal(delta.Ticks, shifted.Ticks);
        Assert.Equal(zero, restored);
        Assert.Equal(delta, observedSpan);
        Assert.Equal(-delta, negativeSpan);

        Assert.True(zero < shifted);
        Assert.True(zero <= shifted);
        Assert.True(shifted > zero);
        Assert.True(shifted >= zero);
        Assert.True(zero.CompareTo(shifted) < 0);
        Assert.Equal(0, zero.CompareTo(defaultInstant));

        LogicalInstant negative = new(-42L);
        Assert.Equal("-42", negative.ToString());
        Assert.Equal(shifted.Ticks.ToString(CultureInfo.InvariantCulture), shifted.ToString());
    }

    /// <summary>
    /// 验证 <see cref="LogicalInstant"/> 在 <c>unchecked</c> 上下文中仍强制执行 <c>checked</c> 溢出保护。
    /// </summary>
    [Fact]
    public void LogicalInstant_OverflowBoundaries_ShouldThrowOverflowExceptionEvenInUncheckedContext()
    {
        LogicalInstant max = new(long.MaxValue);
        LogicalInstant min = new(long.MinValue);

        unchecked
        {
            Assert.Throws<OverflowException>(() => _ = max + TimeSpan.FromTicks(1));
            Assert.Throws<OverflowException>(() => _ = min - TimeSpan.FromTicks(1));
            Assert.Throws<OverflowException>(() => _ = max - min);
        }

        LogicalInstant minMinusMinSpan = min - TimeSpan.MinValue;
        Assert.Equal(LogicalInstant.Zero, minMinusMinSpan);
    }

    /// <summary>
    /// 验证 <see cref="LogicalInterval"/> 的正长度半开区间语义、<see cref="LogicalInterval.Contains"/> 与文本格式。
    /// </summary>
    [Fact]
    public void LogicalInterval_PositiveHalfOpenSpan_ShouldExposeStartEndDurationAndContains()
    {
        LogicalInstant start = new(1_000);
        LogicalInstant end = new(5_000);
        LogicalInterval interval = new(start, end);

        Assert.Equal(start, interval.Start);
        Assert.Equal(end, interval.End);
        Assert.Equal(TimeSpan.FromTicks(4_000), interval.Duration);
        Assert.False(interval.Contains(new LogicalInstant(999)));
        Assert.True(interval.Contains(start));
        Assert.True(interval.Contains(new LogicalInstant(2_500)));
        Assert.False(interval.Contains(end));
        Assert.Equal("[1000, 5000)", interval.ToString());
    }

    /// <summary>
    /// 验证 <see cref="LogicalInterval"/> 在零长度或倒置区间时抛出 <see cref="ArgumentOutOfRangeException"/>，
    /// 并在差值超出 <see cref="TimeSpan"/> 范围时抛出 <see cref="OverflowException"/>。
    /// </summary>
    [Fact]
    public void LogicalInterval_InvalidOrOverflowingBounds_ShouldThrow()
    {
        LogicalInstant point = new(500);
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new LogicalInterval(point, point));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new LogicalInterval(point, new LogicalInstant(499)));
        Assert.Throws<OverflowException>(() =>
            _ = new LogicalInterval(new LogicalInstant(long.MinValue), new LogicalInstant(long.MaxValue)));
    }

    /// <summary>
    /// 验证 <see cref="LogicalInterval.TryComputeNonNegativeSpan"/> 使用 <see cref="Int128"/> 算术处理极端正负刻度而不发生静默溢出。
    /// </summary>
    [Fact]
    public void LogicalInterval_TryComputeNonNegativeSpan_ShouldHandleInt128ExtremeSpansSafely()
    {
        // 1. 零跨度合法且输出 TimeSpan.Zero。
        LogicalInstant t0 = new(12345);
        Assert.True(LogicalInterval.TryComputeNonNegativeSpan(t0, t0, out TimeSpan zeroSpan, out string zeroError));
        Assert.Equal(TimeSpan.Zero, zeroSpan);
        Assert.Equal(string.Empty, zeroError);

        // 2. 负跨度（含极值跨越）必须明确失败而不回绕为正数。
        Assert.False(LogicalInterval.TryComputeNonNegativeSpan(
            new LogicalInstant(long.MaxValue),
            new LogicalInstant(long.MinValue),
            out TimeSpan revSpan,
            out string revError));
        Assert.Equal(TimeSpan.Zero, revSpan);
        Assert.False(string.IsNullOrWhiteSpace(revError));

        // 3. 正跨度但超出 TimeSpan.MaxValue（若使用 64 位减法会回绕）必须被 Int128 精确截获。
        Assert.False(LogicalInterval.TryComputeNonNegativeSpan(
            new LogicalInstant(-10),
            new LogicalInstant(long.MaxValue),
            out TimeSpan hugeSpan,
            out string hugeError));
        Assert.Equal(TimeSpan.Zero, hugeSpan);
        Assert.Contains("TimeSpan.MaxValue", hugeError, StringComparison.Ordinal);

        // 4. 跨越正负原点且恰好不超过 TimeSpan.MaxValue 的最大合法跨度应精确成功。
        Assert.True(LogicalInterval.TryComputeNonNegativeSpan(
            new LogicalInstant(-10),
            new LogicalInstant(long.MaxValue - 10),
            out TimeSpan maxLegalSpan,
            out string maxLegalError));
        Assert.Equal(TimeSpan.MaxValue, maxLegalSpan);
        Assert.Equal(string.Empty, maxLegalError);
    }

    /// <summary>
    /// 验证 <see cref="Revision"/> 的非负约束、全序比较及不提供递增方法的设计不变量。
    /// </summary>
    [Fact]
    public void Revision_NonNegativeOrderingAndNoNextMethod_ShouldBeEnforced()
    {
        Revision defaultRevision = default;
        Revision zero = Revision.Zero;
        Revision one = new(1);
        Revision max = new(long.MaxValue);

        Assert.Equal(zero, defaultRevision);
        Assert.Equal(0L, zero.Value);
        Assert.Equal("0", zero.ToString());
        Assert.Equal(long.MaxValue.ToString(CultureInfo.InvariantCulture), max.ToString());
        Assert.True(zero < one);
        Assert.True(zero <= one);
        Assert.True(one > zero);
        Assert.True(one >= zero);
        Assert.True(one < max);
        Assert.Equal(0, zero.CompareTo(defaultRevision));

        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new Revision(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new Revision(long.MinValue));
        Assert.Null(typeof(Revision).GetMethod("Next"));
    }

    /// <summary>
    /// 验证 <see cref="NamespaceId"/>、<see cref="SymbolName"/> 与 <see cref="RuntimeId"/> 的默认值、解析及跨类型独立性。
    /// </summary>
    [Fact]
    public void SymbolPrimitives_DefaultsParsingAndTypeIndependence_ShouldRespectContract()
    {
        NamespaceId defaultNs = default;
        SymbolName defaultSym = default;
        RuntimeId defaultRt = default;

        Assert.False(defaultNs.IsValid);
        Assert.False(defaultSym.IsValid);
        Assert.False(defaultRt.IsValid);
        Assert.Equal("<uninitialized>", defaultNs.ToString());
        Assert.Equal("<uninitialized>", defaultSym.ToString());
        Assert.Equal("<uninitialized>", defaultRt.ToString());
        Assert.Throws<InvalidOperationException>(() => _ = defaultNs.Value);
        Assert.Throws<InvalidOperationException>(() => _ = defaultSym.Value);
        Assert.Throws<InvalidOperationException>(() => _ = defaultRt.Value);

        NamespaceId ns = new("avls.kernel");
        SymbolName sym = new("avls.kernel");
        RuntimeId rt = new("avls.kernel");

        Assert.True(NamespaceId.TryParse("avls.kernel", out NamespaceId parsedNs));
        Assert.True(SymbolName.TryParse("avls.kernel", out SymbolName parsedSym));
        Assert.True(RuntimeId.TryParse("avls.kernel", out RuntimeId parsedRt));

        Assert.Equal(ns, parsedNs);
        Assert.Equal(sym, parsedSym);
        Assert.Equal(rt, parsedRt);
        Assert.Equal(rt, RuntimeId.Default);
        Assert.True(defaultNs.CompareTo(ns) < 0);
        Assert.True(defaultSym.CompareTo(sym) < 0);
        Assert.True(defaultRt.CompareTo(rt) < 0);

        Assert.False(ns.Equals((object)sym));
        Assert.False(ns.Equals((object)rt));
        Assert.False(sym.Equals((object)rt));
    }

    /// <summary>
    /// 验证符号值类型统一拒绝空值、非法字符及超出 128 个 ASCII 字符长度的输入。
    /// </summary>
    /// <param name="invalidInput">预期被拒绝的非法符号文本。</param>
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("Avls.Kernel")]
    [InlineData("0abc")]
    [InlineData(".abc")]
    [InlineData("abc.")]
    [InlineData("abc..def")]
    [InlineData("abc/def")]
    [InlineData("中文")]
    public void SymbolPrimitives_InvalidGrammar_ShouldBeRejected(string invalidInput)
    {
        Assert.Throws<ArgumentException>(() => _ = new NamespaceId(invalidInput));
        Assert.Throws<ArgumentException>(() => _ = new SymbolName(invalidInput));
        Assert.Throws<ArgumentException>(() => _ = new RuntimeId(invalidInput));
        Assert.False(NamespaceId.TryParse(invalidInput, out _));
        Assert.False(SymbolName.TryParse(invalidInput, out _));
        Assert.False(RuntimeId.TryParse(invalidInput, out _));
    }

    /// <summary>
    /// 验证符号值类型对 <see langword="null"/> 与 128/129 字符边界的严格检查。
    /// </summary>
    [Fact]
    public void SymbolPrimitives_NullAndMaxLengthBounds_ShouldBeEnforced()
    {
        Assert.Throws<ArgumentNullException>(() => _ = new NamespaceId(null!));
        Assert.Throws<ArgumentNullException>(() => _ = new SymbolName(null!));
        Assert.Throws<ArgumentNullException>(() => _ = new RuntimeId(null!));
        Assert.False(NamespaceId.TryParse(null, out _));
        Assert.False(SymbolName.TryParse(null, out _));
        Assert.False(RuntimeId.TryParse(null, out _));

        string valid128 = new('a', 128);
        string invalid129 = new('a', 129);

        Assert.Equal(128, new NamespaceId(valid128).Value.Length);
        Assert.Equal(128, new SymbolName(valid128).Value.Length);
        Assert.Equal(128, new RuntimeId(valid128).Value.Length);

        Assert.Throws<ArgumentException>(() => _ = new NamespaceId(invalid129));
        Assert.Throws<ArgumentException>(() => _ = new SymbolName(invalid129));
        Assert.Throws<ArgumentException>(() => _ = new RuntimeId(invalid129));
    }

    /// <summary>
    /// 验证 <see cref="RuntimeScopeToken"/>、<see cref="OwnerId"/> 与 <see cref="WorkId"/> 的不可伪造作用域隔离语义。
    /// </summary>
    [Fact]
    public void RuntimeIdentityAndWorkId_ScopeTokenIsolation_ShouldRejectCrossRuntimeEquality()
    {
        RuntimeId sameRuntimeId = new("same.runtime");
        RuntimeScopeToken scopeA = new(sameRuntimeId);
        RuntimeScopeToken scopeB = new(sameRuntimeId);

        OwnerId defaultOwner = default;
        Assert.False(defaultOwner.IsValid);
        Assert.Equal(default, defaultOwner.RuntimeId);
        Assert.Equal("<uninitialized>", defaultOwner.ToString());

        NamespaceId ns = new("domain.core");
        SymbolName name = new("actor");
        OwnerId ownerA = new(scopeA, 1, ns, name);
        OwnerId ownerA2 = new(scopeA, 1, ns, name);
        OwnerId ownerB = new(scopeB, 1, ns, name);

        Assert.True(ownerA.IsValid);
        Assert.Equal(sameRuntimeId, ownerA.RuntimeId);
        Assert.Equal(ownerA, ownerA2);
        Assert.NotEqual(ownerA, ownerB);
        Assert.True(defaultOwner.CompareTo(ownerA) < 0);
        Assert.NotEqual(0, ownerA.CompareTo(ownerB));

        WorkId defaultWork = default;
        Assert.False(defaultWork.IsValid);
        Assert.Equal("<uninitialized>", defaultWork.ToString());

        WorkId workA1 = new(scopeA, 1);
        WorkId workA2 = new(scopeA, 2);
        WorkId workB1 = new(scopeB, 1);
        Assert.True(workA1.IsValid);
        Assert.NotEqual(workA1, workB1);
        Assert.True(workA1.CompareTo(workA2) < 0);
        Assert.True(defaultWork.CompareTo(workA1) < 0);

        Assert.Throws<ArgumentException>(() => _ = new RuntimeScopeToken(default));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new OwnerId(scopeA, 0, ns, name));
        Assert.Throws<ArgumentException>(() => _ = new OwnerId(scopeA, 1, default, name));
        Assert.Throws<ArgumentException>(() => _ = new OwnerId(scopeA, 1, ns, default));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new WorkId(scopeA, 0));
    }

    /// <summary>
    /// 验证 <see cref="WorkOrderKey"/> 仅按 <c>(DueAt, OrderSequence)</c> 全序比较且禁止非正排序序号。
    /// </summary>
    [Fact]
    public void WorkOrderKey_FifoTotalOrderAndValidation_ShouldBeDeterministic()
    {
        WorkOrderKey uninitialized = default;
        Assert.False(uninitialized.IsValid);
        Assert.Equal("<uninitialized>", uninitialized.ToString());

        WorkOrderKey t10Seq1 = new(new LogicalInstant(10), 1);
        WorkOrderKey t10Seq2 = new(new LogicalInstant(10), 2);
        WorkOrderKey t20Seq1 = new(new LogicalInstant(20), 1);

        Assert.True(t10Seq1.IsValid);
        Assert.True(t10Seq1.CompareTo(t10Seq2) < 0);
        Assert.True(t10Seq2.CompareTo(t20Seq1) < 0);
        Assert.Equal("(10, seq#1)", t10Seq1.ToString());

        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new WorkOrderKey(new LogicalInstant(10), 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new WorkOrderKey(new LogicalInstant(10), -5));
    }

    /// <summary>
    /// 验证 <see cref="TransactionHandle"/> 与 <see cref="Unit"/> 的元数据完整性、作用域校验及单位值语义。
    /// </summary>
    [Fact]
    public void TransactionHandleAndUnit_MetadataAndValidation_ShouldRespectContract()
    {
        TransactionHandle defaultToken = default;
        Assert.False(defaultToken.IsValid);
        Assert.Equal("<uninitialized>", defaultToken.ToString());

        RuntimeScopeToken scopeA = new(new RuntimeId("rt.a"));
        RuntimeScopeToken scopeB = new(new RuntimeId("rt.b"));
        OwnerId ownerA = new(scopeA, 1, new NamespaceId("ns"), new SymbolName("owner"));
        OwnerId ownerB = new(scopeB, 1, new NamespaceId("ns"), new SymbolName("owner"));

        TransactionHandle token = new(
            scopeA,
            0,
            ownerA,
            new NamespaceId("ns.tx"),
            new SymbolName("do_work"),
            TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable,
            RejectionPolicy.Consumable);

        Assert.True(token.IsValid);
        Assert.Equal(ownerA, token.Owner);
        Assert.Equal(RejectionPolicy.Consumable, token.DefaultRejectionPolicy);
        Assert.DoesNotContain(typeof(TransactionHandle).GetProperties(), p => p.PropertyType == typeof(Type));
        Assert.DoesNotContain(typeof(QueryHandle).GetProperties(), p => p.PropertyType == typeof(Type));
        Assert.True(defaultToken.CompareTo(token) < 0);

        Assert.Throws<ArgumentException>(() => _ = new TransactionHandle(
            scopeA,
            0,
            ownerB,
            new NamespaceId("ns.tx"),
            new SymbolName("bad"),
            TransactionPermissions.All,
            RejectionPolicy.MustSucceed));

        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new TransactionHandle(
            scopeA,
            -1,
            ownerA,
            new NamespaceId("ns.tx"),
            new SymbolName("bad"),
            TransactionPermissions.All,
            RejectionPolicy.MustSucceed));

        Unit unitA = Unit.Value;
        Unit unitB = default;
        Assert.Equal(unitB, unitA);
        Assert.Equal(0, unitA.CompareTo(unitB));
        Assert.Equal("()", unitA.ToString());
    }

    /// <summary>
    /// 验证 R3.1 新增原语 <see cref="ExternalPrincipalId"/>、<see cref="CallerPrincipal"/>、
    /// <see cref="QueryHandle"/> 与 <see cref="CapabilityAccessModes"/>
    /// 的作用域隔离、默认值守卫与确定性比较语义。
    /// </summary>
    [Fact]
    public void R31IdentityPrimitives_ScopeIsolationValidationAndOrdering_ShouldRespectContract()
    {
        var scopeA = new RuntimeScopeToken(new RuntimeId("same.rt"));
        var scopeB = new RuntimeScopeToken(new RuntimeId("same.rt"));
        var ns = new NamespaceId("ext.ns");
        var sym = new SymbolName("agent");

        ExternalPrincipalId defaultExt = default;
        Assert.False(defaultExt.IsValid);
        Assert.Equal("<uninitialized>", defaultExt.ToString());

        var extA = new ExternalPrincipalId(scopeA, 1, ns, sym);
        var extB = new ExternalPrincipalId(scopeB, 1, ns, sym);
        Assert.True(extA.IsValid);
        Assert.NotEqual(extA, extB);
        Assert.True(defaultExt.CompareTo(extA) < 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new ExternalPrincipalId(scopeA, 0, ns, sym));

        var ownerA = new OwnerId(scopeA, 1, ns, sym);
        CallerPrincipal defaultCaller = default;
        Assert.False(defaultCaller.IsValid);
        Assert.Equal(CallerPrincipalKind.None, defaultCaller.Kind);
        Assert.Throws<ArgumentException>(() => CallerPrincipal.FromOwner(default));
        Assert.Throws<ArgumentException>(() => CallerPrincipal.FromExternal(default));

        CallerPrincipal ownerPrincipal = CallerPrincipal.FromOwner(ownerA);
        CallerPrincipal extPrincipal = CallerPrincipal.FromExternal(extA);
        CallerPrincipal adminPrincipal = CallerPrincipal.CreateAdmin(scopeA);

        Assert.True(ownerPrincipal.IsValid);
        Assert.True(extPrincipal.IsValid);
        Assert.True(adminPrincipal.IsValid);
        Assert.Equal(CallerPrincipalKind.Owner, ownerPrincipal.Kind);
        Assert.Equal(ownerA, ownerPrincipal.Owner);
        Assert.Equal(CallerPrincipalKind.External, extPrincipal.Kind);
        Assert.Equal(extA, extPrincipal.ExternalPrincipal);
        Assert.Equal(CallerPrincipalKind.RuntimeAdmin, adminPrincipal.Kind);
        Assert.True(ownerPrincipal.CompareTo(extPrincipal) < 0);

        var ownerB = new OwnerId(scopeB, 1, ns, sym);
        var commandA = new TransactionHandle(scopeA, 0, ownerA, ns, sym, TransactionPermissions.All, RejectionPolicy.MustSucceed);
        var commandB = new TransactionHandle(scopeB, 0, ownerB, ns, sym, TransactionPermissions.All, RejectionPolicy.MustSucceed);
        Assert.True(commandA.IsValid);
        Assert.NotEqual(commandA, commandB);
        Assert.True(default(TransactionHandle).CompareTo(commandA) < 0);

        QueryHandle defaultQuery = default;
        Assert.False(defaultQuery.IsValid);
        var queryA = new QueryHandle(scopeA, 0, ownerA, ns, new SymbolName("read_val"));
        Assert.True(queryA.IsValid);
        Assert.NotEqual(queryA, new QueryHandle(scopeB, 0, ownerB, ns, new SymbolName("read_val")));
        Assert.True(defaultQuery.CompareTo(queryA) < 0);
        Assert.Equal(
            CapabilityAccessModes.Execute | CapabilityAccessModes.Invoke | CapabilityAccessModes.Schedule | CapabilityAccessModes.Predict,
            CapabilityAccessModes.AllCommandModes);
    }
}
