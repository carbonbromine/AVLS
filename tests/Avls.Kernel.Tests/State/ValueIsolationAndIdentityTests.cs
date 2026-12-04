// ============================================================================
// 模块分层：Test - Layer 1 State 验收测试（Avls.Kernel.Tests.State）
// 文件职责：验证 R07/G07 直接值深度不可变静态证明（DirectValueSafety）、
//           F02/G07 编解码值隔离（JsonValueCodec、DelegateValueCodec、复用缓冲区防御性拷贝、异常/空值语义）
//           以及 F01 运行实例作用域隔离、所有者唯一写入权、读取白名单、同值写版本递增与历史快照不可变性。
// ============================================================================

using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Tests.State;

/// <summary>
/// 针对 <c>Avls.Kernel.State</c> 双路径值隔离（R07 / F02 / G07）与身份/所有权作用域隔离（F01）的 L1.1 验收测试。
/// </summary>
public sealed class ValueIsolationAndIdentityTests
{
    private enum SampleMode
    {
        Idle = 0,
        Active = 1,
    }

    private readonly record struct ProvenReadOnlyPoint(
        int X,
        long Y,
        string Label,
        LogicalInstant Timestamp,
        ImmutableArray<int> Tags);

    private sealed record ProvenSealedRecord
    {
        public int Id { get; init; }
        public string Name { get; init; } = string.Empty;
        public Revision Version { get; init; }
        public Guid CorrelationId { get; init; }
        public ProvenReadOnlyPoint Anchor { get; init; }
    }

    private sealed class CyclicImmutableNode
    {
        public CyclicImmutableNode(string label, CyclicImmutableNode? next)
        {
            Label = label;
            Next = next;
        }

        public string Label { get; }
        public CyclicImmutableNode? Next { get; }
    }

    private sealed class MutualCyclicNodeA
    {
        public MutualCyclicNodeA(int id, MutualCyclicNodeB? peer)
        {
            Id = id;
            Peer = peer;
        }

        public int Id { get; }
        public MutualCyclicNodeB? Peer { get; }
    }

    private sealed class MutualCyclicNodeB
    {
        public MutualCyclicNodeB(string name, MutualCyclicNodeA? peer)
        {
            Name = name;
            Peer = peer;
        }

        public string Name { get; }
        public MutualCyclicNodeA? Peer { get; }
    }

    private sealed class CyclicWithMutablePeerA
    {
        public CyclicWithMutablePeerA(CyclicWithMutablePeerB? peer)
        {
            Peer = peer;
        }

        public CyclicWithMutablePeerB? Peer { get; }
    }

    private sealed class CyclicWithMutablePeerB
    {
        public CyclicWithMutablePeerB(CyclicWithMutablePeerA? peer, int counter)
        {
            Peer = peer;
            Counter = counter;
        }

        public CyclicWithMutablePeerA? Peer { get; }
        public int Counter { get; set; }
    }

    private record struct MutablePt(int X, int Y);

    private readonly struct ReadOnlyStructWithList
    {
        public readonly List<int> Items;

        public ReadOnlyStructWithList(List<int> items)
        {
            Items = items;
        }
    }

    private readonly struct ReadOnlyStructWithArray
    {
        public readonly int[] Buffer;

        public ReadOnlyStructWithArray(int[] buffer)
        {
            Buffer = buffer;
        }
    }

    [StructLayout(LayoutKind.Explicit)]
    private readonly struct ExplicitLayoutReadOnlyStruct
    {
        [FieldOffset(0)]
        public readonly int IntBits;

        [FieldOffset(0)]
        public readonly float FloatBits;

        public ExplicitLayoutReadOnlyStruct(int intBits, float floatBits)
        {
            IntBits = intBits;
            FloatBits = floatBits;
        }
    }

    private record OpenRecord(int Id, string Name);

    private sealed class SealedClassWithMutableProperty
    {
        public int MutableValue { get; set; }
    }

    private sealed class SealedClassWithMutableField
    {
        public int RawCount;

        public SealedClassWithMutableField(int rawCount)
        {
            RawCount = rawCount;
        }
    }

    private readonly struct MiddleBadStruct
    {
        public readonly ImmutableArray<List<int>> InnerItems;

        public MiddleBadStruct(ImmutableArray<List<int>> innerItems)
        {
            InnerItems = innerItems;
        }
    }

    private sealed class OuterBadWrapper
    {
        public readonly MiddleBadStruct Middle;

        public OuterBadWrapper(MiddleBadStruct middle)
        {
            Middle = middle;
        }
    }

    private sealed class MutableAggregate
    {
        public string Label { get; set; } = string.Empty;
        public List<string> Tags { get; set; } = [];
        public int[] Scores { get; set; } = [];
    }

    private sealed class CyclicMutableAggregate
    {
        public string Name { get; set; } = string.Empty;
        public CyclicMutableAggregate? Self { get; set; }
    }

    /// <summary>
    /// 模拟有缺陷的编解码器：每次 Encode 均复用并暴露同一个内部可变 byte[] 缓冲区。
    /// </summary>
    private sealed class ReusingBufferAggregateCodec : IValueCodec<MutableAggregate>
    {
        private readonly JsonValueCodec<MutableAggregate> _inner = new();
        private byte[] _sharedBuffer = new byte[256];

        public byte[] Encode(MutableAggregate value)
        {
            var encoded = _inner.Encode(value);
            if (_sharedBuffer.Length < encoded.Length)
            {
                _sharedBuffer = new byte[encoded.Length];
            }

            Array.Fill(_sharedBuffer, (byte)' ');
            Buffer.BlockCopy(encoded, 0, _sharedBuffer, 0, encoded.Length);
            return _sharedBuffer;
        }

        public MutableAggregate Decode(ReadOnlySpan<byte> data) => _inner.Decode(data);

        public void CorruptSharedBuffer() => Array.Fill(_sharedBuffer, (byte)0xFF);
    }

    private sealed class NullReturningEncodeCodec : IValueCodec<MutableAggregate>
    {
        public byte[] Encode(MutableAggregate value) => null!;

        public MutableAggregate Decode(ReadOnlySpan<byte> data) => new();
    }

    private sealed class NullReturningDecodeCodec : IValueCodec<MutableAggregate>
    {
        public byte[] Encode(MutableAggregate value) => [1, 2, 3];

        public MutableAggregate Decode(ReadOnlySpan<byte> data) => null!;
    }

    private static readonly Type[] ProvenImmutableTypeList =
    [
        typeof(bool),
        typeof(byte),
        typeof(sbyte),
        typeof(short),
        typeof(ushort),
        typeof(int),
        typeof(uint),
        typeof(long),
        typeof(ulong),
        typeof(char),
        typeof(float),
        typeof(double),
        typeof(decimal),
        typeof(Half),
        typeof(Int128),
        typeof(UInt128),
        typeof(string),
        typeof(Guid),
        typeof(TimeSpan),
        typeof(Rune),
        typeof(Index),
        typeof(Range),
        typeof(LogicalInstant),
        typeof(NamespaceId),
        typeof(Revision),
        typeof(SymbolName),
        typeof(SampleMode),
        typeof(int?),
        typeof(ImmutableArray<int>),
        typeof(ImmutableArray<string>),
        typeof(RuntimeId),
        typeof(OwnerId),
        typeof(ParticipantId),
        typeof(StateKeyId),
        typeof(StateKey<int>),
        typeof(StatePrecondition),
        typeof(WorkId),
        typeof(WorkOrderKey),
        typeof(OperationToken),
        typeof(WorkIssuer),
        typeof(FactCoordinate),
        typeof(RejectionReason),
        typeof(ValidationResult),
        typeof(Unit),
        typeof(ParticipantResult),
        typeof(ParticipantResult<int>),
        typeof(CandidateResult),
        typeof(CandidateResult<string>),
        typeof(CommandResult),
        typeof(ProvenReadOnlyPoint),
        typeof(ProvenSealedRecord),
        typeof(CyclicImmutableNode),
        typeof(MutualCyclicNodeA),
        typeof(ImmutableArray<ProvenSealedRecord>),
        typeof(ProvenReadOnlyPoint?),
    ];

    /// <summary>
    /// R07 / G07：验证 <see cref="DirectValueSafety"/> 放行全部白名单标量、L0 原语、枚举、
    /// 可空值类型、<see cref="ImmutableArray{T}"/>、内核只读身份值类型、只读结构体、init-only 密封记录及严格只读循环密封类。
    /// </summary>
    [Fact]
    public void DirectValueSafety_AcceptsProvenImmutableTypes()
    {
        foreach (var type in ProvenImmutableTypeList)
        {
            var ok = DirectValueSafety.TryVerifyDeeplyImmutable(type, out var reason);

            Assert.True(ok, $"Expected '{type.FullName}' to be proven deeply immutable, but got: {reason}");
            Assert.Equal(string.Empty, reason);

            DirectValueSafety.EnsureDeeplyImmutable(type);
        }
    }

    private static readonly (Type Type, string ExpectedPathFragment, string ExpectedDetailFragment)[] RejectedMutableTypeList =
    [
        (typeof(object), "'Object'", "non-concrete base type"),
        (typeof(int[]), "'Int32[]'", "mutable array"),
        (typeof(List<int>), "'List`1'", "non-sealed reference type"),
        (typeof(Dictionary<string, int>), "'Dictionary`2'", "non-sealed reference type"),
        (typeof(IReadOnlyList<int>), "'IReadOnlyList`1'", "interface"),
        (typeof(Func<int>), "'Func`1'", "delegate"),
        (typeof(nint), "'IntPtr'", "native pointer handle"),
        (typeof(nuint), "'UIntPtr'", "native pointer handle"),
        (typeof(MutablePt), "'MutablePt'", "without the 'readonly' modifier"),
        (typeof(ReadOnlyStructWithList), "'ReadOnlyStructWithList.Items'", "non-sealed reference type"),
        (typeof(ReadOnlyStructWithArray), "'ReadOnlyStructWithArray.Buffer'", "mutable array"),
        (typeof(ExplicitLayoutReadOnlyStruct), "'ExplicitLayoutReadOnlyStruct'", "LayoutKind.Explicit"),
        (typeof(OpenRecord), "'OpenRecord'", "non-sealed reference type"),
        (typeof(SealedClassWithMutableProperty), "'SealedClassWithMutableProperty.<MutableValue>k__BackingField'", "not readonly/init-only"),
        (typeof(SealedClassWithMutableField), "'SealedClassWithMutableField.RawCount'", "not readonly/init-only"),
        (typeof(ImmutableArray<List<int>>), "'ImmutableArray`1[]'", "non-sealed reference type"),
        (typeof(ImmutableDictionary<int, int>), "'ImmutableDictionary`2", string.Empty),
        (typeof(ImmutableList<int>), "'ImmutableList`1", string.Empty),
        (typeof(ParticipantResult<List<int>>), "'ParticipantResult`1._value'", "non-sealed reference type"),
        (typeof(OuterBadWrapper), "'OuterBadWrapper.Middle.InnerItems[]'", "non-sealed reference type"),
        (typeof(CyclicWithMutablePeerA), "'CyclicWithMutablePeerA.<Peer>k__BackingField.<Counter>k__BackingField'", "not readonly/init-only"),
        (typeof(MutablePt?), "'Nullable`1.Value'", "without the 'readonly' modifier"),
        (typeof(ImmutableArray<>), "'ImmutableArray`1'", "open generic"),
        (typeof(Span<int>), "'Span`1'", "ref-struct"),
        (typeof(int).MakePointerType(), "'Int32*'", "pointer"),
        (typeof(int).MakeByRefType(), "'Int32&'", "by-ref"),
    ];

    /// <summary>
    /// R07 / G07：验证 <see cref="DirectValueSafety"/> 保守拒绝各类可变/非密封/原生句柄/显式布局类型，
    /// 并输出精确到字段路径的可诊断拒绝信息。
    /// </summary>
    [Fact]
    public void DirectValueSafety_RejectsMutableOrUnprovenTypesWithFieldPathDiagnostics()
    {
        foreach (var (type, expectedPathFragment, expectedDetailFragment) in RejectedMutableTypeList)
        {
            var ok = DirectValueSafety.TryVerifyDeeplyImmutable(type, out var reason);

            Assert.False(ok, $"Expected '{type.FullName}' to be rejected by DirectValueSafety.");
            Assert.NotEmpty(reason);
            Assert.Contains(expectedPathFragment, reason, StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(expectedDetailFragment))
            {
                Assert.Contains(expectedDetailFragment, reason, StringComparison.Ordinal);
            }

            var ex = Assert.Throws<InvalidOperationException>(() => DirectValueSafety.EnsureDeeplyImmutable(type));
            Assert.Contains(expectedPathFragment, ex.Message, StringComparison.Ordinal);
            Assert.Contains("IValueCodec<T>", ex.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// R07 / G07：验证 <c>ValueSlotIsolation&lt;T&gt;.CreateDirect</c> 对未通过证明的类型直接拒绝，不静默降级为 JSON。
    /// </summary>
    [Fact]
    public void ValueSlotIsolation_CreateDirect_RejectsMutableTypeWithoutSilentFallback()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ValueSlotIsolation<List<string>>.CreateDirect());
        Assert.Contains("List`1", ex.Message, StringComparison.Ordinal);
        Assert.Contains("IValueCodec<T>", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// F02 / G07：验证 <see cref="JsonValueCodec{T}"/> 在写入后修改原始嵌套集合/数组、
    /// 以及读取后修改返回聚合时，均不会污染权威存储、二次读取或历史快照。
    /// </summary>
    [Fact]
    public void JsonValueCodec_IsolatesMutationsOnOriginalAndReturnedAggregates()
    {
        var codec = new JsonValueCodec<MutableAggregate>();
        var (store0, writer, key) = CreateSingleCodecSlot(codec);

        var original = new MutableAggregate
        {
            Label = "v1",
            Tags = ["alpha", "beta"],
            Scores = [10, 20],
        };

        var store1 = store0.WithWrite(key, original, new Revision(1), writer);
        var snap1 = new StateSnapshot(store1, new LogicalInstant(100), new Revision(1), 0, 0);

        // 写入后立即篡改原始对象及其嵌套集合与数组。
        original.Label = "corrupted-original";
        original.Tags.Add("injected");
        original.Tags[0] = "tampered";
        original.Scores[0] = -999;

        var read1 = store1.Read(key, writer);
        Assert.Equal("v1", read1.Label);
        Assert.Equal(new[] { "alpha", "beta" }, read1.Tags);
        Assert.Equal(new[] { 10, 20 }, read1.Scores);

        // 读取后篡改返回实例，二次读取与历史快照均必须不受影响。
        read1.Label = "corrupted-read";
        read1.Tags.Clear();
        read1.Scores[1] = -777;

        var read2 = store1.Read(key, writer);
        Assert.NotSame(read1, read2);
        Assert.Equal("v1", read2.Label);
        Assert.Equal(new[] { "alpha", "beta" }, read2.Tags);
        Assert.Equal(new[] { 10, 20 }, read2.Scores);

        var fromSnap = snap1.Read(key);
        Assert.NotSame(read2, fromSnap);
        Assert.Equal("v1", fromSnap.Label);
        Assert.Equal(new[] { "alpha", "beta" }, fromSnap.Tags);
        Assert.Equal(new[] { 10, 20 }, fromSnap.Scores);
    }

    /// <summary>
    /// F02 / G07：验证 <see cref="JsonValueCodec{T}"/> 在构造时防御性冻结 <see cref="JsonSerializerOptions"/> 副本，
    /// 外部后续修改原选项对象不会破坏编码确定性。
    /// </summary>
    [Fact]
    public void JsonValueCodec_SnapshotsSerializerOptionsDefensively()
    {
        var options = new JsonSerializerOptions { WriteIndented = false };
        var codec = new JsonValueCodec<MutableAggregate>(options);

        var sample = new MutableAggregate { Label = "det", Tags = ["a"], Scores = [1] };
        var beforeMutation = codec.Encode(sample);

        options.WriteIndented = true;
        options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;

        var afterMutation = codec.Encode(sample);
        Assert.Equal(beforeMutation, afterMutation);
    }

    /// <summary>
    /// F02 / G07：验证 <see cref="DelegateValueCodec{T}"/> 完整隔离原始对象、返回对象以及解码委托内对字节数组的就地篡改。
    /// </summary>
    [Fact]
    public void DelegateValueCodec_IsolatesAggregatesAndDecodeByteArrayMutation()
    {
        var codec = new DelegateValueCodec<MutableAggregate>(
            encode: agg =>
            {
                using var stream = new MemoryStream();
                using var bw = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
                bw.Write(agg.Label);
                bw.Write(agg.Tags.Count);
                foreach (var tag in agg.Tags)
                {
                    bw.Write(tag);
                }

                bw.Write(agg.Scores.Length);
                foreach (var score in agg.Scores)
                {
                    bw.Write(score);
                }

                bw.Flush();
                return stream.ToArray();
            },
            decode: bytes =>
            {
                MutableAggregate result;
                using (var stream = new MemoryStream(bytes, writable: false))
                using (var br = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false))
                {
                    var label = br.ReadString();
                    var tagCount = br.ReadInt32();
                    var tags = new List<string>(tagCount);
                    for (var i = 0; i < tagCount; i++)
                    {
                        tags.Add(br.ReadString());
                    }

                    var scoreCount = br.ReadInt32();
                    var scores = new int[scoreCount];
                    for (var i = 0; i < scoreCount; i++)
                    {
                        scores[i] = br.ReadInt32();
                    }

                    result = new MutableAggregate { Label = label, Tags = tags, Scores = scores };
                }

                // 故意在解码委托内就地破坏传入的 byte[]，验证运行时独占缓冲未受影响。
                Array.Fill(bytes, (byte)0xAA);
                return result;
            });

        var (store0, writer, key) = CreateSingleCodecSlot(codec);
        var original = new MutableAggregate { Label = "bin", Tags = ["k1", "k2"], Scores = [7, 9] };
        var store1 = store0.WithWrite(key, original, new Revision(1), writer);

        original.Label = "changed";
        original.Tags.Add("extra");
        original.Scores[0] = 0;

        var first = store1.Read(key, writer);
        first.Tags[0] = "mutated";
        first.Scores[1] = -1;

        var second = store1.Read(key, writer);
        Assert.NotSame(first, second);
        Assert.Equal("bin", second.Label);
        Assert.Equal(new[] { "k1", "k2" }, second.Tags);
        Assert.Equal(new[] { 7, 9 }, second.Scores);
    }

    /// <summary>
    /// F02 / G07：证明即使有缺陷的 <see cref="IValueCodec{T}"/> 在 <c>Encode</c> 中复用缓存 <c>byte[]</c>
    /// 并在返回后立即破坏或覆盖该数组，运行时的防御性复制仍可保证已存储缓冲区毫发无损。
    /// </summary>
    [Fact]
    public void ReusingBufferCodec_CannotCorruptRuntimeOwnedBuffer()
    {
        var buggyCodec = new ReusingBufferAggregateCodec();
        var (scope, owner, writer) = CreateScopeAndParticipant(Guid.Parse("11111111-1111-1111-1111-111111111111"));

        var key1 = new StateKey<MutableAggregate>(scope, 0, owner, new SymbolName("slot-a"), ValueStorageMode.Codec, allowNull: false);
        var key2 = new StateKey<MutableAggregate>(scope, 1, owner, new SymbolName("slot-b"), ValueStorageMode.Codec, allowNull: false);
        var isolation = ValueSlotIsolation<MutableAggregate>.CreateCodec(buggyCodec, allowNull: false);

        var registry = new StateRegistry(
            scope,
            [
                new StateSlotDescriptor(key1.Id, writer, isolation, allowedReaders: null),
                new StateSlotDescriptor(key2.Id, writer, isolation, allowedReaders: null),
            ],
            ImmutableDictionary<OwnerId, ParticipantId>.Empty.Add(owner, writer));

        var store = new StateStore(registry, ImmutableDictionary<int, StateCell>.Empty);
        store = store.WithWrite(key1, new MutableAggregate { Label = "first", Tags = ["t1"], Scores = [11] }, new Revision(1), writer);

        // 1. 写入后直接用 0xFF 破坏编解码器缓存的共享数组。
        buggyCodec.CorruptSharedBuffer();
        var afterCorrupt = store.Read(key1, writer);
        Assert.Equal("first", afterCorrupt.Label);
        Assert.Equal(new[] { "t1" }, afterCorrupt.Tags);
        Assert.Equal(new[] { 11 }, afterCorrupt.Scores);

        // 2. 再次使用同一编解码器写入第二个槽位，覆盖共享数组内容。
        store = store.WithWrite(key2, new MutableAggregate { Label = "second", Tags = ["t2", "t3"], Scores = [22, 33] }, new Revision(2), writer);
        buggyCodec.CorruptSharedBuffer();

        var firstStillIntact = store.Read(key1, writer);
        var secondIntact = store.Read(key2, writer);
        Assert.Equal("first", firstStillIntact.Label);
        Assert.Equal(new[] { "t1" }, firstStillIntact.Tags);
        Assert.Equal(new[] { 11 }, firstStillIntact.Scores);
        Assert.Equal("second", secondIntact.Label);
        Assert.Equal(new[] { "t2", "t3" }, secondIntact.Tags);
        Assert.Equal(new[] { 22, 33 }, secondIntact.Scores);
    }

    /// <summary>
    /// F02 / G07：验证编解码器抛出异常、返回 <see langword="null"/> 字节数组、解码出 <see langword="null"/>
    /// 以及编码循环引用 JSON 对象时，均以 <see cref="InvalidOperationException"/> 明确失败且不污染原存储。
    /// </summary>
    [Fact]
    public void CodecFailures_ThrowInvalidOperationExceptionCleanly()
    {
        // 1. Encode 返回 null 字节数组。
        var (nullEncStore, nullEncWriter, nullEncKey) = CreateSingleCodecSlot(new NullReturningEncodeCodec());
        var encNullEx = Assert.Throws<InvalidOperationException>(() =>
            nullEncStore.WithWrite(nullEncKey, new MutableAggregate { Label = "x" }, new Revision(1), nullEncWriter));
        Assert.Contains("returned null", encNullEx.Message, StringComparison.Ordinal);
        Assert.False(nullEncStore.TryRead(nullEncKey, nullEncWriter, out _, out _));

        // 2. Decode 返回 null（allowNull: false）。
        var (nullDecStore0, nullDecWriter, nullDecKey) = CreateSingleCodecSlot(new NullReturningDecodeCodec());
        var nullDecStore1 = nullDecStore0.WithWrite(nullDecKey, new MutableAggregate { Label = "x" }, new Revision(1), nullDecWriter);
        var decNullEx = Assert.Throws<InvalidOperationException>(() => nullDecStore1.Read(nullDecKey, nullDecWriter));
        Assert.Contains("returned null", decNullEx.Message, StringComparison.Ordinal);

        // 3. 循环引用 JSON 对象编码失败。
        var cyclicCodec = new JsonValueCodec<CyclicMutableAggregate>();
        var cyclicNode = new CyclicMutableAggregate { Name = "loop" };
        cyclicNode.Self = cyclicNode;
        Assert.Throws<InvalidOperationException>(() => cyclicCodec.Encode(cyclicNode));

        // 4. 非法 JSON 字节与 JSON null 文本解码失败。
        var jsonCodec = new JsonValueCodec<MutableAggregate>();
        Assert.Throws<InvalidOperationException>(() => jsonCodec.Decode("{invalid"u8));
        Assert.Throws<InvalidOperationException>(() => jsonCodec.Decode("null"u8));

        // 5. DelegateValueCodec 委托抛异常时原 StateStore 保持完好。
        var throwingCodec = new DelegateValueCodec<MutableAggregate>(
            encode: _ => throw new InvalidOperationException("encode boom"),
            decode: _ => throw new InvalidOperationException("decode boom"));
        var (throwStore, throwWriter, throwKey) = CreateSingleCodecSlot(throwingCodec);
        var throwEx = Assert.Throws<InvalidOperationException>(() =>
            throwStore.WithWrite(throwKey, new MutableAggregate { Label = "fail" }, new Revision(1), throwWriter));
        Assert.Equal("encode boom", throwEx.Message);
        Assert.False(throwStore.TryRead(throwKey, throwWriter, out _, out _));

        // 6. DelegateValueCodec 构造参数校验。
        Assert.Throws<ArgumentNullException>(() => new DelegateValueCodec<int>(null!, _ => 0));
        Assert.Throws<ArgumentNullException>(() => new DelegateValueCodec<int>(_ => Array.Empty<byte>(), null!));
    }

    /// <summary>
    /// F02 / G07：验证 <c>allowNull: false</c> 拒绝 <see langword="null"/> 写入（抛出 <see cref="ArgumentNullException"/>），
    /// 而 <c>allowNull: true</c> 严格区分“未初始化缺失槽位”与“已初始化为 <see langword="null"/>”。
    /// </summary>
    [Fact]
    public void AllowNullPolicy_RejectsNullByDefaultAndDistinguishesMissingFromExplicitNull()
    {
        var (scope, owner, writer) = CreateScopeAndParticipant(Guid.Parse("22222222-2222-2222-2222-222222222222"));

        var strictDirectKey = new StateKey<string?>(scope, 0, owner, new SymbolName("strict-text"), ValueStorageMode.Direct, allowNull: false);
        var nullableDirectKey = new StateKey<string?>(scope, 1, owner, new SymbolName("nullable-text"), ValueStorageMode.Direct, allowNull: true);
        var strictCodecKey = new StateKey<MutableAggregate?>(scope, 2, owner, new SymbolName("strict-agg"), ValueStorageMode.Codec, allowNull: false);
        var nullableCodecKey = new StateKey<MutableAggregate?>(scope, 3, owner, new SymbolName("nullable-agg"), ValueStorageMode.Codec, allowNull: true);

        var jsonCodec = new JsonValueCodec<MutableAggregate?>();
        var registry = new StateRegistry(
            scope,
            [
                new StateSlotDescriptor(strictDirectKey.Id, writer, ValueSlotIsolation<string?>.CreateDirect(allowNull: false), null),
                new StateSlotDescriptor(nullableDirectKey.Id, writer, ValueSlotIsolation<string?>.CreateDirect(allowNull: true), null),
                new StateSlotDescriptor(strictCodecKey.Id, writer, ValueSlotIsolation<MutableAggregate?>.CreateCodec(jsonCodec, allowNull: false), null),
                new StateSlotDescriptor(nullableCodecKey.Id, writer, ValueSlotIsolation<MutableAggregate?>.CreateCodec(jsonCodec, allowNull: true), null),
            ],
            ImmutableDictionary<OwnerId, ParticipantId>.Empty.Add(owner, writer));

        var store0 = new StateStore(registry, ImmutableDictionary<int, StateCell>.Empty);

        // allowNull: false 拒绝 null 写入。
        Assert.Throws<ArgumentNullException>(() => store0.WithWrite(strictDirectKey, null, new Revision(1), writer));
        Assert.Throws<ArgumentNullException>(() => store0.WithWrite(strictCodecKey, null, new Revision(1), writer));

        // allowNull: true 初始未赋值 -> TryRead == false 且 Read 抛 KeyNotFoundException。
        Assert.False(store0.TryRead(nullableDirectKey, writer, out var missingText, out var missingTextRev));
        Assert.Null(missingText);
        Assert.Equal(Revision.Zero, missingTextRev);
        Assert.Throws<KeyNotFoundException>(() => store0.Read(nullableDirectKey, writer));

        Assert.False(store0.TryRead(nullableCodecKey, writer, out var missingAgg, out var missingAggRev));
        Assert.Null(missingAgg);
        Assert.Equal(Revision.Zero, missingAggRev);

        // 显式写入 null -> TryRead == true, value == null, lastWriteRevision == 1。
        var store1 = store0
            .WithWrite(nullableDirectKey, null, new Revision(1), writer)
            .WithWrite(nullableCodecKey, null, new Revision(1), writer);

        Assert.True(store1.TryRead(nullableDirectKey, writer, out var explicitNullText, out var textRev1));
        Assert.Null(explicitNullText);
        Assert.Equal(new Revision(1), textRev1);
        Assert.Null(store1.Read(nullableDirectKey, writer));

        Assert.True(store1.TryRead(nullableCodecKey, writer, out var explicitNullAgg, out var aggRev1));
        Assert.Null(explicitNullAgg);
        Assert.Equal(new Revision(1), aggRev1);
        Assert.Null(store1.Read(nullableCodecKey, writer));

        // 覆盖为非空后再写回 null，历史快照仍保留非空值。
        var store2 = store1.WithWrite(nullableCodecKey, new MutableAggregate { Label = "present" }, new Revision(2), writer);
        var snap2 = new StateSnapshot(store2, new LogicalInstant(20), new Revision(2), 0, 0);
        var store3 = store2.WithWrite(nullableCodecKey, null, new Revision(3), writer);

        Assert.True(store3.TryRead(nullableCodecKey, writer, out var clearedAgg, out var aggRev3));
        Assert.Null(clearedAgg);
        Assert.Equal(new Revision(3), aggRev3);
        Assert.Equal("present", snap2.Read(nullableCodecKey)?.Label);
    }

    /// <summary>
    /// F01：验证即使两个运行实例使用完全相同的 <see cref="RuntimeId"/>（如确定性重放场景），
    /// 其各自签发的 <see cref="OwnerId"/>、<see cref="ParticipantId"/>、<see cref="StateKey{T}"/> 与 <see cref="StateKeyId"/>
    /// 也因 <c>RuntimeScopeToken</c> 引用身份独立而互不相等且互相拒绝。
    /// </summary>
    [Fact]
    public void TwoRuntimesWithIdenticalRuntimeId_RejectEachOthersHandles()
    {
        var sharedId = new RuntimeId(Guid.Parse("33333333-3333-3333-3333-333333333333"));
        var ns = new NamespaceId("sim.core");
        var ownerName = new SymbolName("actor");
        var keyName = new SymbolName("energy");

        var scope1 = new RuntimeScopeToken(sharedId);
        var owner1 = new OwnerId(scope1, 1, ns, ownerName);
        var participant1 = new ParticipantId(scope1, 1, ns, ownerName);
        var key1 = new StateKey<int>(scope1, 0, owner1, keyName, ValueStorageMode.Direct, allowNull: false);
        var registry1 = new StateRegistry(
            scope1,
            [new StateSlotDescriptor(key1.Id, participant1, ValueSlotIsolation<int>.CreateDirect(), ImmutableHashSet.Create(participant1))],
            ImmutableDictionary<OwnerId, ParticipantId>.Empty.Add(owner1, participant1));
        var store1 = new StateStore(registry1, ImmutableDictionary<int, StateCell>.Empty)
            .WithWrite(key1, 100, new Revision(1), participant1);
        var snap1 = new StateSnapshot(store1, new LogicalInstant(10), new Revision(1), 0, 0);

        var scope2 = new RuntimeScopeToken(sharedId);
        var owner2 = new OwnerId(scope2, 1, ns, ownerName);
        var participant2 = new ParticipantId(scope2, 1, ns, ownerName);
        var key2 = new StateKey<int>(scope2, 0, owner2, keyName, ValueStorageMode.Direct, allowNull: false);

        // 诊断 RuntimeId 完全一致，但跨实例句柄绝不相等。
        Assert.Equal(owner1.RuntimeId, owner2.RuntimeId);
        Assert.NotEqual(owner1, owner2);
        Assert.NotEqual(participant1, participant2);
        Assert.NotEqual(key1, key2);
        Assert.NotEqual(key1.Id, key2.Id);

        // 注册表与存储拒绝来自另一实例的所有者、参与者与状态键。
        Assert.False(registry1.TryGetOwnerWriter(owner2, out _));
        Assert.Throws<InvalidOperationException>(() => store1.Read(key2, participant1));
        Assert.Throws<InvalidOperationException>(() => store1.WithWrite(key2, 200, new Revision(2), participant1));
        Assert.Throws<InvalidOperationException>(() => store1.TryGetLastWriteRevision(key2.Id, participant1, out _));
        Assert.Throws<InvalidOperationException>(() => snap1.Read(key2));
        Assert.Throws<InvalidOperationException>(() => snap1.TryGetLastWriteRevision(key2.Id, out _));

        // 另一实例的同编号参与者不能写入或读取受限槽位。
        Assert.Throws<UnauthorizedAccessException>(() => store1.WithWrite(key1, 200, new Revision(2), participant2));
        Assert.Throws<UnauthorizedAccessException>(() => store1.Read(key1, participant2));
        Assert.Throws<UnauthorizedAccessException>(() => store1.TryGetLastWriteRevision(key1.Id, participant2, out _));
    }

    /// <summary>
    /// F01：验证同一运行实例内共享完全相同 <see cref="NamespaceId"/> 与 <see cref="SymbolName"/> 的两个 <see cref="OwnerId"/>
    /// 拥有不同 <see cref="OwnerId.Token"/>，彼此状态与写入权限严格隔离。
    /// </summary>
    [Fact]
    public void DistinctOwnersWithSameNamespaceAndName_HaveDistinctTokensAndIsolatedState()
    {
        var scope = new RuntimeScopeToken(new RuntimeId(Guid.Parse("44444444-4444-4444-4444-444444444444")));
        var sharedNs = new NamespaceId("device.sensor");
        var sharedName = new SymbolName("thermal");
        var stateName = new SymbolName("temp");

        var owner1 = new OwnerId(scope, 1, sharedNs, sharedName);
        var owner2 = new OwnerId(scope, 2, sharedNs, sharedName);
        var writer1 = new ParticipantId(scope, 1, sharedNs, sharedName);
        var writer2 = new ParticipantId(scope, 2, sharedNs, sharedName);

        Assert.NotEqual(owner1.Token, owner2.Token);
        Assert.NotEqual(owner1, owner2);
        Assert.NotEqual(writer1, writer2);

        var key1 = new StateKey<int>(scope, 0, owner1, stateName, ValueStorageMode.Direct, allowNull: false);
        var key2 = new StateKey<int>(scope, 1, owner2, stateName, ValueStorageMode.Direct, allowNull: false);
        var isolation = ValueSlotIsolation<int>.CreateDirect();

        var registry = new StateRegistry(
            scope,
            [
                new StateSlotDescriptor(key1.Id, writer1, isolation, allowedReaders: null),
                new StateSlotDescriptor(key2.Id, writer2, isolation, allowedReaders: null),
            ],
            ImmutableDictionary<OwnerId, ParticipantId>.Empty
                .Add(owner1, writer1)
                .Add(owner2, writer2));

        var store = new StateStore(registry, ImmutableDictionary<int, StateCell>.Empty)
            .WithWrite(key1, 25, new Revision(1), writer1)
            .WithWrite(key2, 80, new Revision(2), writer2);

        Assert.Equal(25, store.Read(key1));
        Assert.Equal(80, store.Read(key2));
        Assert.Throws<UnauthorizedAccessException>(() => store.WithWrite(key2, 99, new Revision(3), writer1));
        Assert.Throws<UnauthorizedAccessException>(() => store.WithWrite(key1, 99, new Revision(3), writer2));
    }

    /// <summary>
    /// F01：验证所有未初始化 <see langword="default"/> 身份/状态键句柄及错误槽位类型在全部入口均干净失败。
    /// </summary>
    [Fact]
    public void DefaultHandlesAndMismatchedSlotTypes_FailCleanlyEverywhere()
    {
        Assert.False(default(RuntimeId).IsValid);
        Assert.Equal("<uninitialized>", default(RuntimeId).ToString());
        Assert.Throws<ArgumentException>(() => new RuntimeId(Guid.Empty));
        Assert.Throws<ArgumentException>(() => new RuntimeScopeToken(default));

        var (scope, owner, writer) = CreateScopeAndParticipant(Guid.Parse("55555555-5555-5555-5555-555555555555"));
        var validKey = new StateKey<int>(scope, 0, owner, new SymbolName("count"), ValueStorageMode.Direct, allowNull: false);
        var registry = new StateRegistry(
            scope,
            [new StateSlotDescriptor(validKey.Id, writer, ValueSlotIsolation<int>.CreateDirect(), ImmutableHashSet<ParticipantId>.Empty)],
            ImmutableDictionary<OwnerId, ParticipantId>.Empty.Add(owner, writer));
        var store = new StateStore(registry, ImmutableDictionary<int, StateCell>.Empty)
            .WithWrite(validKey, 7, new Revision(1), writer);
        var snapshot = new StateSnapshot(store, new LogicalInstant(1), new Revision(1), 0, 0);

        // default OwnerId / ParticipantId / StateKey<T> / StateKeyId。
        Assert.False(default(OwnerId).IsValid);
        Assert.True(default(OwnerId).CompareTo(owner) < 0);
        Assert.False(registry.TryGetOwnerWriter(default, out _));

        Assert.False(default(ParticipantId).IsValid);
        Assert.True(default(ParticipantId).CompareTo(writer) < 0);
        Assert.Throws<UnauthorizedAccessException>(() => store.WithWrite(validKey, 8, new Revision(2), default(ParticipantId)));
        Assert.Throws<UnauthorizedAccessException>(() => store.Read(validKey, default(ParticipantId)));

        StateKey<int> defaultKey = default;
        Assert.False(defaultKey.IsValid);
        Assert.False(defaultKey.Id.IsValid);
        Assert.Throws<InvalidOperationException>(() => store.Read(defaultKey));
        Assert.Throws<InvalidOperationException>(() => store.TryRead(defaultKey, writer, out _, out _));
        Assert.Throws<InvalidOperationException>(() => store.WithWrite(defaultKey, 1, new Revision(2), writer));
        Assert.Throws<InvalidOperationException>(() => snapshot.Read(defaultKey));
        Assert.Throws<InvalidOperationException>(() => snapshot.GetLastWriteRevision(defaultKey));

        StateKeyId defaultKeyId = default;
        Assert.False(defaultKeyId.IsValid);
        Assert.True(defaultKeyId.CompareTo(validKey.Id) < 0);
        Assert.Throws<InvalidOperationException>(() => store.TryGetLastWriteRevision(defaultKeyId, null, out _));
        Assert.Throws<ArgumentException>(() => new StatePrecondition(defaultKeyId, Revision.Zero));

        // 槽位索引相同但 CLR 值类型不匹配的键也必须被拒绝。
        var wrongTypeKey = new StateKey<string>(scope, 0, owner, new SymbolName("count"), ValueStorageMode.Direct, allowNull: false);
        Assert.Throws<InvalidOperationException>(() => store.Read(wrongTypeKey));
        Assert.Throws<InvalidOperationException>(() => store.TryGetLastWriteRevision(wrongTypeKey.Id, null, out _));
    }

    /// <summary>
    /// F01：验证读取白名单（<c>AllowedReaders</c>）严格拒绝未授权读者，同时始终允许权威写者、白名单读者与外部已提交快照读取。
    /// </summary>
    [Fact]
    public void ReadWhitelist_EnforcesAuthorizedReadersWhileAllowingWriterAndSnapshot()
    {
        var scope = new RuntimeScopeToken(new RuntimeId(Guid.Parse("66666666-6666-6666-6666-666666666666")));
        var ns = new NamespaceId("security");
        var ownerA = new OwnerId(scope, 1, ns, new SymbolName("vault"));
        var writerA = new ParticipantId(scope, 1, ns, new SymbolName("vault-owner"));
        var allowedReaderB = new ParticipantId(scope, 2, ns, new SymbolName("auditor"));
        var outsiderC = new ParticipantId(scope, 3, ns, new SymbolName("outsider"));

        var restrictedKey = new StateKey<int>(scope, 0, ownerA, new SymbolName("secret"), ValueStorageMode.Direct, allowNull: false);
        var privateOnlyKey = new StateKey<int>(scope, 1, ownerA, new SymbolName("private-only"), ValueStorageMode.Direct, allowNull: false);
        var openKey = new StateKey<int>(scope, 2, ownerA, new SymbolName("public-info"), ValueStorageMode.Direct, allowNull: false);
        var isolation = ValueSlotIsolation<int>.CreateDirect();

        var registry = new StateRegistry(
            scope,
            [
                new StateSlotDescriptor(restrictedKey.Id, writerA, isolation, ImmutableHashSet.Create(allowedReaderB)),
                new StateSlotDescriptor(privateOnlyKey.Id, writerA, isolation, ImmutableHashSet<ParticipantId>.Empty),
                new StateSlotDescriptor(openKey.Id, writerA, isolation, allowedReaders: null),
            ],
            ImmutableDictionary<OwnerId, ParticipantId>.Empty.Add(ownerA, writerA));

        var store = new StateStore(registry, ImmutableDictionary<int, StateCell>.Empty)
            .WithWrite(restrictedKey, 42, new Revision(1), writerA)
            .WithWrite(privateOnlyKey, 99, new Revision(1), writerA)
            .WithWrite(openKey, 7, new Revision(1), writerA);

        // 写者（即使未显式出现在 AllowedReaders 中）与白名单读者均可读取。
        Assert.Equal(42, store.Read(restrictedKey, writerA));
        Assert.Equal(42, store.Read(restrictedKey, allowedReaderB));
        Assert.True(store.TryGetLastWriteRevision(restrictedKey.Id, allowedReaderB, out var revB));
        Assert.Equal(new Revision(1), revB);

        // 未授权读者在 Read / TryRead / TryGetLastWriteRevision 均被拒绝。
        Assert.Throws<UnauthorizedAccessException>(() => store.Read(restrictedKey, outsiderC));
        Assert.Throws<UnauthorizedAccessException>(() => store.TryRead(restrictedKey, outsiderC, out _, out _));
        Assert.Throws<UnauthorizedAccessException>(() => store.TryGetLastWriteRevision(restrictedKey.Id, outsiderC, out _));

        // 空白名单仅允许写者自身读取。
        Assert.Equal(99, store.Read(privateOnlyKey, writerA));
        Assert.Throws<UnauthorizedAccessException>(() => store.Read(privateOnlyKey, allowedReaderB));
        Assert.Throws<UnauthorizedAccessException>(() => store.Read(privateOnlyKey, outsiderC));

        // AllowedReaders == null 允许同实例任意参与者读取。
        Assert.Equal(7, store.Read(openKey, outsiderC));

        // 外部只读 StateSnapshot（reader: null）仍可观察已提交值。
        var snapshot = new StateSnapshot(store, new LogicalInstant(50), new Revision(1), activePendingWorkCount: 2, blockedWorkCount: 1);
        Assert.Equal(42, snapshot.Read(restrictedKey));
        Assert.Equal(99, snapshot.Read(privateOnlyKey));
        Assert.Equal(2, snapshot.ActivePendingWorkCount);
        Assert.Equal(1, snapshot.BlockedWorkCount);
    }

    /// <summary>
    /// F01：验证显式同值写入仍递增 <c>LastWriteRevision</c>，且历史 <see cref="StateSnapshot"/> 不受后续写入影响。
    /// </summary>
    [Fact]
    public void SameValueWrite_BumpsLastWriteRevisionAndPreservesHistoricalSnapshot()
    {
        var (scope, owner, writer) = CreateScopeAndParticipant(Guid.Parse("77777777-7777-7777-7777-777777777777"));
        var key = new StateKey<int>(scope, 0, owner, new SymbolName("level"), ValueStorageMode.Direct, allowNull: false);
        var registry = new StateRegistry(
            scope,
            [new StateSlotDescriptor(key.Id, writer, ValueSlotIsolation<int>.CreateDirect(), null)],
            ImmutableDictionary<OwnerId, ParticipantId>.Empty.Add(owner, writer));

        var store0 = new StateStore(registry, ImmutableDictionary<int, StateCell>.Empty);
        var store1 = store0.WithWrite(key, 50, new Revision(1), writer);
        var snap1 = new StateSnapshot(store1, new LogicalInstant(10), new Revision(1), 0, 0);

        // 显式写入完全相同的值 50，局部版本号必须推进到 Revision(2)。
        var store2 = store1.WithWrite(key, 50, new Revision(2), writer);
        var snap2 = new StateSnapshot(store2, new LogicalInstant(20), new Revision(2), 0, 0);

        // 写入新值 75 到 Revision(3)。
        var store3 = store2.WithWrite(key, 75, new Revision(3), writer);

        Assert.False(store0.TryRead(key, writer, out _, out _));

        Assert.True(snap1.TryRead(key, out var v1, out var r1));
        Assert.Equal(50, v1);
        Assert.Equal(new Revision(1), r1);
        Assert.Equal(new Revision(1), snap1.GetLastWriteRevision(key));

        Assert.True(snap2.TryRead(key, out var v2, out var r2));
        Assert.Equal(50, v2);
        Assert.Equal(new Revision(2), r2);
        Assert.Equal(new Revision(2), snap2.GetLastWriteRevision(key));

        Assert.True(store3.TryRead(key, writer, out var v3, out var r3));
        Assert.Equal(75, v3);
        Assert.Equal(new Revision(3), r3);
    }

    private static (RuntimeScopeToken Scope, OwnerId Owner, ParticipantId Writer) CreateScopeAndParticipant(Guid guid)
    {
        var scope = new RuntimeScopeToken(new RuntimeId(guid));
        var ns = new NamespaceId("test.state");
        var owner = new OwnerId(scope, 1, ns, new SymbolName("owner"));
        var writer = new ParticipantId(scope, 1, ns, new SymbolName("writer"));
        return (scope, owner, writer);
    }

    private static (StateStore Store, ParticipantId Writer, StateKey<MutableAggregate> Key) CreateSingleCodecSlot(
        IValueCodec<MutableAggregate> codec)
    {
        var (scope, owner, writer) = CreateScopeAndParticipant(Guid.Parse("88888888-8888-8888-8888-888888888888"));
        var key = new StateKey<MutableAggregate>(scope, 0, owner, new SymbolName("agg"), ValueStorageMode.Codec, allowNull: false);
        var isolation = ValueSlotIsolation<MutableAggregate>.CreateCodec(codec, allowNull: false);
        var registry = new StateRegistry(
            scope,
            [new StateSlotDescriptor(key.Id, writer, isolation, allowedReaders: null)],
            ImmutableDictionary<OwnerId, ParticipantId>.Empty.Add(owner, writer));
        return (new StateStore(registry, ImmutableDictionary<int, StateCell>.Empty), writer, key);
    }
}
