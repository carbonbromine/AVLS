// ============================================================================
// 模块分层：Test - K0 Foundation.State 隔离与授权测试（Avls.Kernel.Tests.Foundation.State）
// 文件职责：验证深度不可变安全白名单 DirectValueSafety、编解码防御性缓冲复制与每次物化隔离、
//           AllowNull 策略、AllowedReaders 读白名单与隐式 Owner 读权以及 StateSnapshot 不可变性。
// ============================================================================

using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;

namespace Avls.Kernel.Tests.Foundation.State;

/// <summary>
/// 针对 <see cref="Avls.Kernel.Foundation.State"/> 隔离机制、注册表与快照不可变性的测试套件。
/// </summary>
public sealed class StateIsolationTests
{
    private enum SampleEnum
    {
        Alpha = 0,
        Beta = 1
    }

    private sealed class MutableBox
    {
        public int Value { get; set; }
        public List<string> Items { get; set; } = [];
    }

    private class NonSealedImmutableBase
    {
        public readonly int FixedValue = 1;
    }

    private sealed class SealedMutableFieldClass
    {
        public int MutableField = 0;
    }

    private sealed class SealedDeeplyImmutableClass
    {
        public readonly int Count;
        public readonly string Label;
        public readonly ImmutableArray<LogicalInstant> Timestamps;

        public SealedDeeplyImmutableClass(int count, string label, ImmutableArray<LogicalInstant> timestamps)
        {
            Count = count;
            Label = label;
            Timestamps = timestamps;
        }
    }

    private struct MutableNonReadOnlyStruct
    {
        public int Counter;

        public MutableNonReadOnlyStruct(int counter)
        {
            Counter = counter;
        }
    }

    private readonly struct ReadOnlyStructHoldingMutableRef
    {
        public readonly MutableBox Inner;

        public ReadOnlyStructHoldingMutableRef(MutableBox inner)
        {
            Inner = inner;
        }
    }

    private readonly struct ReadOnlyStructHoldingArray
    {
        public readonly int[] Buffer;

        public ReadOnlyStructHoldingArray(int[] buffer)
        {
            Buffer = buffer;
        }
    }

    [StructLayout(LayoutKind.Explicit)]
    private readonly struct ExplicitLayoutStruct
    {
        [FieldOffset(0)]
        public readonly int X;
    }

    private readonly record struct DeeplyImmutableRecordStruct(
        LogicalInstant At,
        Revision Version,
        ImmutableArray<int> Scores);

    private sealed record PrimitiveJsonDto(
        LogicalInstant At,
        Revision Version,
        LogicalInterval Window,
        string Tag);

    private sealed class RetainingBufferCodec : IValueCodec<MutableBox>
    {
        private byte[] _lastEncoded = [];

        public byte[] Encode(MutableBox value)
        {
            var text = $"{value.Value}:{string.Join(',', value.Items)}";
            _lastEncoded = Encoding.UTF8.GetBytes(text);
            return _lastEncoded;
        }

        public MutableBox Decode(ReadOnlySpan<byte> payload)
        {
            var text = Encoding.UTF8.GetString(payload);
            var sep = text.IndexOf(':');
            var val = int.Parse(text[..sep]);
            var itemsPart = text[(sep + 1)..];
            var items = string.IsNullOrEmpty(itemsPart)
                ? new List<string>()
                : [.. itemsPart.Split(',')];
            return new MutableBox { Value = val, Items = items };
        }

        public void CorruptLastReturnedBuffer()
        {
            Array.Fill(_lastEncoded, (byte)'X');
        }
    }

    /// <summary>
    /// 验证 <see cref="DirectValueSafety"/> 允许全部白名单类型、枚举、深度不可变密封类与只读结构体，
    /// 同时严格拒绝任何可能携带可变引用的类型。
    /// </summary>
    [Fact]
    public void DirectValueSafety_AllowedVsRejectedTypes_ShouldBeConservativelyEnforced()
    {
        // 1. 允许的深度不可变类型（含 K0 原语、Nullable、ImmutableArray 与密封只读聚合）。
        Type[] allowedTypes =
        [
            typeof(int),
            typeof(string),
            typeof(Guid),
            typeof(TimeSpan),
            typeof(Half),
            typeof(Int128),
            typeof(UInt128),
            typeof(Rune),
            typeof(Index),
            typeof(Range),
            typeof(SampleEnum),
            typeof(LogicalInstant),
            typeof(LogicalInterval),
            typeof(Revision),
            typeof(NamespaceId),
            typeof(SymbolName),
            typeof(RuntimeId),
            typeof(OwnerId),
            typeof(WorkId),
            typeof(WorkOrderKey),
            typeof(TransactionToken),
            typeof(ExternalPrincipalId),
            typeof(CallerPrincipal),
            typeof(ExportId),
            typeof(QueryToken),
            typeof(CapabilityOperationKind),
            typeof(CapabilityAccessModes),
            typeof(Unit),
            typeof(int?),
            typeof(LogicalInstant?),
            typeof(ImmutableArray<int>),
            typeof(ImmutableArray<DeeplyImmutableRecordStruct>),
            typeof(DeeplyImmutableRecordStruct),
            typeof(SealedDeeplyImmutableClass)
        ];

        foreach (Type type in allowedTypes)
        {
            Assert.True(
                DirectValueSafety.IsDeeplyImmutable(type, out string reason),
                $"Expected '{type.Name}' to be accepted, but rejected: {reason}");
        }

        // 2. 必须拒绝的类型（数组、接口、委托、object、非密封类、可变字段、非 readonly 结构体、显式布局、含比较器接口集合等）。
        Type[] rejectedTypes =
        [
            typeof(int[]),
            typeof(IReadOnlyList<int>),
            typeof(Action),
            typeof(object),
            typeof(nint),
            typeof(nuint),
            typeof(MutableBox),
            typeof(NonSealedImmutableBase),
            typeof(SealedMutableFieldClass),
            typeof(MutableNonReadOnlyStruct),
            typeof(ReadOnlyStructHoldingMutableRef),
            typeof(ReadOnlyStructHoldingArray),
            typeof(ExplicitLayoutStruct),
            typeof(ImmutableDictionary<string, int>),
            typeof(ImmutableList<int>),
            typeof(ImmutableHashSet<int>),
            typeof(ImmutableArray<MutableBox>)
        ];

        foreach (Type type in rejectedTypes)
        {
            Assert.False(
                DirectValueSafety.IsDeeplyImmutable(type, out _),
                $"Expected '{type.Name}' to be rejected without IValueCodec<T>.");
            Assert.Throws<InvalidOperationException>(() => DirectValueSafety.ValidateOrThrow(type));
        }
    }

    /// <summary>
    /// 验证 <see cref="ValueSlotIsolation{T}"/> 对编解码器返回的字节数组执行防御性拷贝，
    /// 并在每次物化时构造全新隔离实例。
    /// </summary>
    [Fact]
    public void CodecIsolation_DefensiveCopyAndFreshDecode_ShouldPreventSharedBufferOrInstanceMutation()
    {
        var codec = new RetainingBufferCodec();
        var isolation = new ValueSlotIsolation<MutableBox>(codec, allowNull: false);
        Assert.Equal(ValueStorageMode.Codec, isolation.StorageMode);

        var original = new MutableBox { Value = 42, Items = ["a", "b"] };
        object? stored = isolation.Freeze(original);

        // 1. 即使编解码器保留了返回数组并就地篡改，且调用方修改原对象，已冻结载荷也绝对不受影响。
        codec.CorruptLastReturnedBuffer();
        original.Value = 999;
        original.Items.Add("mutated");

        MutableBox firstRead = isolation.Materialize(stored);
        Assert.Equal(42, firstRead.Value);
        Assert.Equal(["a", "b"], firstRead.Items);

        // 2. 修改首次物化结果不影响第二次物化，证明每次 Decode 都返回独立实例。
        firstRead.Value = -1;
        firstRead.Items.Clear();

        MutableBox secondRead = isolation.Materialize(stored);
        Assert.NotSame(firstRead, secondRead);
        Assert.Equal(42, secondRead.Value);
        Assert.Equal(["a", "b"], secondRead.Items);
    }

    /// <summary>
    /// 验证 <see cref="JsonValueCodec{T}"/> 与 <see cref="DelegateValueCodec{T}"/> 往返隔离及空字节返回值保护。
    /// </summary>
    [Fact]
    public void JsonAndDelegateCodecs_RoundTripAndNullGuards_ShouldBehaveCorrectly()
    {
        var jsonCodec = new JsonValueCodec<MutableBox>();
        var jsonIsolation = new ValueSlotIsolation<MutableBox>(jsonCodec, allowNull: false);
        var source = new MutableBox { Value = 7, Items = ["x"] };
        object? frozen = jsonIsolation.Freeze(source);
        source.Items.Add("y");

        MutableBox materialized = jsonIsolation.Materialize(frozen);
        Assert.Equal(7, materialized.Value);
        Assert.Equal(["x"], materialized.Items);

        var delegateCodec = new DelegateValueCodec<MutableBox>(
            box => BitConverter.GetBytes(box.Value),
            span => new MutableBox { Value = BitConverter.ToInt32(span) });
        var delIsolation = new ValueSlotIsolation<MutableBox>(delegateCodec, allowNull: false);
        MutableBox delDecoded = delIsolation.Materialize(delIsolation.Freeze(new MutableBox { Value = 88 }));
        Assert.Equal(88, delDecoded.Value);

        var nullReturningCodec = new DelegateValueCodec<MutableBox>(
            _ => null!,
            _ => null!);
        var nullGuardIsolation = new ValueSlotIsolation<MutableBox>(nullReturningCodec, allowNull: false);
        Assert.Throws<InvalidOperationException>(() => nullGuardIsolation.Freeze(new MutableBox()));
        Assert.Throws<InvalidOperationException>(() => nullGuardIsolation.Materialize(new byte[] { 1 }));
        Assert.Throws<ArgumentNullException>(() => _ = new DelegateValueCodec<int>(null!, _ => 0));
        Assert.Throws<ArgumentNullException>(() => _ = new DelegateValueCodec<int>(_ => [], null!));
    }

    /// <summary>
    /// 回归测试（BUG-01）：验证 <see cref="JsonValueCodec{T}"/> 往返序列化包含非零
    /// <see cref="LogicalInstant"/>、<see cref="Revision"/> 与 <see cref="LogicalInterval"/> 的 DTO 时，
    /// 不会因缺失反序列化构造标注而静默归零。
    /// </summary>
    [Fact]
    public void JsonValueCodec_PrimitiveStructsRoundTrip_ShouldPreserveNonZeroValues()
    {
        var codec = new JsonValueCodec<PrimitiveJsonDto>();
        var isolation = new ValueSlotIsolation<PrimitiveJsonDto>(codec, allowNull: false);

        var tStart = new LogicalInstant(TimeSpan.FromHours(9).Ticks);
        var tEnd = new LogicalInstant(TimeSpan.FromHours(10).Ticks);
        var dto = new PrimitiveJsonDto(
            At: new LogicalInstant(TimeSpan.FromMinutes(570).Ticks),
            Version: new Revision(42),
            Window: new LogicalInterval(tStart, tEnd),
            Tag: "roundtrip");

        object? frozen = isolation.Freeze(dto);
        PrimitiveJsonDto materialized = isolation.Materialize(frozen);

        Assert.Equal(dto.At, materialized.At);
        Assert.Equal(dto.Version, materialized.Version);
        Assert.Equal(dto.Window, materialized.Window);
        Assert.Equal(tEnd - tStart, materialized.Window.Duration);
        Assert.Equal("roundtrip", materialized.Tag);
    }

    /// <summary>
    /// 验证状态槽位的 <c>allowNull</c> 控制策略，以及装配期防重、冻结后拒绝注册与外域所有者拒绝。
    /// </summary>
    [Fact]
    public void StateRegistry_AllowNullAndRegistrationRules_ShouldBeEnforced()
    {
        RuntimeScopeToken scope = new(new RuntimeId("state.test"));
        RuntimeScopeToken foreignScope = new(new RuntimeId("state.test"));
        OwnerId owner = new(scope, 1, new NamespaceId("ns"), new SymbolName("owner"));
        OwnerId foreignOwner = new(foreignScope, 1, new NamespaceId("ns"), new SymbolName("owner"));

        StateRegistry registry = new(scope);

        // 1. allowNull = false 拒绝 null 初值。
        Assert.Throws<InvalidOperationException>(() =>
            registry.Register<string>(owner, new SymbolName("non_null"), null!, codec: null, allowNull: false, allowedReaders: null));

        // 2. allowNull = true 允许 null 初值与读写，且非空槽位写入 null 时抛出异常。
        StateKey<string> nullableKey = registry.Register<string>(
            owner,
            new SymbolName("nullable_text"),
            null!,
            codec: null,
            allowNull: true,
            allowedReaders: null);
        StateKey<string> requiredKey = registry.Register(
            owner,
            new SymbolName("required_text"),
            "initial",
            codec: null,
            allowNull: false,
            allowedReaders: null);

        // 3. 重复 (Owner, Name) 或外域 Owner 必须被拒绝。
        Assert.Throws<InvalidOperationException>(() =>
            registry.Register(owner, new SymbolName("required_text"), "dup", null, false, null));
        Assert.Throws<ArgumentException>(() =>
            registry.Register(foreignOwner, new SymbolName("x"), 1, null, false, null));
        Assert.Throws<ArgumentException>(() =>
            registry.Register(owner, new SymbolName("bad_reader"), 1, null, false, [foreignOwner]));

        StateStore store0 = registry.FreezeAndCreateInitialStore();

        // 4. 冻结后禁止再注册。
        Assert.Throws<InvalidOperationException>(() =>
            registry.Register(owner, new SymbolName("after_freeze"), 1, null, false, null));

        Assert.Null(store0.Read(nullableKey, owner));
        Assert.Equal("initial", store0.Read(requiredKey, owner));

        StateStore store1 = store0.Write(nullableKey, owner, "filled", new Revision(1));
        Assert.Equal("filled", store1.Read(nullableKey, owner));

        StateStore store2 = store1.Write<string>(nullableKey, owner, null!, new Revision(2));
        Assert.Null(store2.Read(nullableKey, owner));

        Assert.Throws<InvalidOperationException>(() =>
            store2.Write<string>(requiredKey, owner, null!, new Revision(3)));
    }

    /// <summary>
    /// 验证 <c>AllowedReaders</c> 读取授权语义（含所有者隐式保留读权、未授权抛异常及信任视图全读）
    /// 与 <see cref="StateSnapshot"/> 的跨提交不可变性。
    /// </summary>
    [Fact]
    public void StateStoreAndSnapshot_AllowedReadersAndSnapshotImmutability_ShouldHold()
    {
        RuntimeScopeToken scope = new(new RuntimeId("auth.test"));
        RuntimeScopeToken foreignScope = new(new RuntimeId("auth.test"));
        OwnerId ownerA = new(scope, 1, new NamespaceId("ns"), new SymbolName("owner_a"));
        OwnerId readerB = new(scope, 2, new NamespaceId("ns"), new SymbolName("reader_b"));
        OwnerId outsiderC = new(scope, 3, new NamespaceId("ns"), new SymbolName("outsider_c"));
        OwnerId foreignOwner = new(foreignScope, 1, new NamespaceId("ns"), new SymbolName("owner_a"));

        StateRegistry registry = new(scope);
        StateKey<MutableBox> restrictedKey = registry.Register(
            ownerA,
            new SymbolName("secret_box"),
            new MutableBox { Value = 10, Items = ["init"] },
            new JsonValueCodec<MutableBox>(),
            allowNull: false,
            allowedReaders: [readerB]);

        StateKey<int> publicKey = registry.Register(
            ownerA,
            new SymbolName("public_counter"),
            100,
            codec: null,
            allowNull: false,
            allowedReaders: null);

        StateStore store0 = registry.FreezeAndCreateInitialStore();

        // 1. OwnerA 即使未在 allowedReaders 中显式列出，仍隐式保有读权；ReaderB 有读权；OutsiderC 与外域均抛 UnauthorizedAccessException。
        Assert.Equal(10, store0.Read(restrictedKey, ownerA).Value);
        Assert.Equal(10, store0.Read(restrictedKey, readerB).Value);
        Assert.Equal(100, store0.Read(publicKey, outsiderC));

        Assert.Throws<UnauthorizedAccessException>(() => store0.Read(restrictedKey, outsiderC));
        Assert.Throws<UnauthorizedAccessException>(() => store0.TryRead(restrictedKey, outsiderC, out _, out _));
        Assert.Throws<UnauthorizedAccessException>(() => store0.GetLastWriteRevision(restrictedKey, outsiderC));
        Assert.Throws<UnauthorizedAccessException>(() => store0.Read(restrictedKey, foreignOwner));
        Assert.Throws<UnauthorizedAccessException>(() => store0.Read(publicKey, foreignOwner));

        // 2. 非所有者不得写入；default 键抛出 ArgumentException。
        Assert.Throws<UnauthorizedAccessException>(() =>
            store0.Write(publicKey, readerB, 200, new Revision(1)));
        Assert.Throws<ArgumentException>(() =>
            store0.Read(default(StateKey<int>), ownerA));

        // 3. 捕获 Rev 0 快照后继续写入 Rev 1：旧快照不可变，且修改快照返回的可变对象不污染快照本身。
        var snapshot0 = new StateSnapshot(scope, new LogicalInstant(100), Revision.Zero, store0);
        StateStore store1 = store0.Write(
            restrictedKey,
            ownerA,
            new MutableBox { Value = 99, Items = ["updated"] },
            new Revision(1));
        var snapshot1 = new StateSnapshot(scope, new LogicalInstant(200), new Revision(1), store1);

        MutableBox snap0First = snapshot0.Read(restrictedKey);
        Assert.Equal(10, snap0First.Value);
        Assert.Equal(Revision.Zero, snapshot0.GetLastWriteRevision(restrictedKey));

        snap0First.Value = -999;
        snap0First.Items.Add("tamper");

        MutableBox snap0Second = snapshot0.Read(restrictedKey);
        Assert.Equal(10, snap0Second.Value);
        Assert.Equal(["init"], snap0Second.Items);

        Assert.True(snapshot1.TryRead(restrictedKey, out MutableBox snap1Read, out Revision snap1WriteRev));
        Assert.Equal(99, snap1Read.Value);
        Assert.Equal(new Revision(1), snap1WriteRev);
    }
}
