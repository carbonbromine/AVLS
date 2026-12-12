// ============================================================================
// 模块分层：Test - Avls.Kernel.Tests.Foundation.State
// 文件职责：验证状态授权、载荷内存边界及并发快照，替代旧存储分支与类型白名单测试。
// ============================================================================

using System.Reflection;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;
using static Avls.Kernel.Tests.Foundation.Primitives.BinaryFixture;

namespace Avls.Kernel.Tests.Foundation.State;

/// <summary>覆盖 R4 V01–V06、A01–A03、C06，验证字节隔离、私有槽位、显式授权和内容边界。</summary>
public sealed class StateIsolationTests
{
    /// <summary>替代旧类型白名单，检查可访问载荷表面、工厂和底层存储，阻止任何可变引用逃逸。</summary>
    [Fact]
    public void EncodedOnly_NoBackingBufferOrObjectStorage()
    {
        var type = typeof(EncodedValue);
        Assert.True(type.IsSealed);
        Assert.Empty(type.GetConstructors());
        Assert.Empty(type.GetFields(BindingFlags.Instance | BindingFlags.Public));
        Assert.Equal(typeof(int), Assert.Single(type.GetProperties()).PropertyType);
        var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
        Assert.Equal(["CopyFrom", "CopyTo", "ToArray", "get_Length"], methods.Select(m => m.Name).Order(StringComparer.Ordinal));
        Assert.Equal(typeof(byte[]), Assert.Single(type.GetFields(BindingFlags.NonPublic | BindingFlags.Instance)).FieldType);
        Assert.Equal(type, typeof(StateCell).GetProperty("Value")?.PropertyType);
        Assert.Equal(type, typeof(PendingWorkEntry).GetProperty("Args", BindingFlags.Instance | BindingFlags.NonPublic)?.PropertyType);
        Assert.Equal(type, typeof(TransactionHandler).GetMethod("Invoke")?.ReturnType);
        Assert.Equal(type, typeof(QueryHandler).GetMethod("Invoke")?.ReturnType);
        Assert.False(typeof(StateHandle).IsGenericType);
        Assert.False(typeof(TransactionHandle).IsGenericType);
        Assert.False(typeof(QueryHandle).IsGenericType);
    }

    /// <summary>输入、返回数组及目标缓冲区可任意改写，绝不影响已编码的非文本原始字节。</summary>
    [Fact]
    public void V01_V02_CopyFromAndCopyTo_NeverAlias()
    {
        byte[] source = [0xff, 0xfe, 0, 0x80];
        var value = EncodedValue.CopyFrom(source);
        Array.Clear(source);
        var array = value.ToArray();
        Assert.Equal(new byte[] { 255, 254, 0, 128 }, array);
        var copy = new byte[5];
        value.CopyTo(copy.AsSpan(1));
        Assert.Equal(array, copy[1..]);
        Array.Clear(array);
        Array.Fill(copy, (byte)1);
        Assert.Equal(new byte[] { 255, 254, 0, 128 }, value.ToArray());
        Assert.Throws<ArgumentException>(() => value.CopyTo(new byte[3]));
        Assert.NotSame(value.ToArray(), value.ToArray());
        var empty = EncodedValue.CopyFrom([]);
        Assert.Equal(0, empty.Length);
        Assert.NotSame(empty.ToArray(), empty.ToArray());
    }

    /// <summary>冻结前失败不会消耗槽位，显式验证器从初值到每次写入都生效，冻结后禁止补权。</summary>
    [Fact]
    public void StateRegistry_ValidationAndRegistrationRules_ShouldBeEnforced()
    {
        var scope = new RuntimeScopeToken(RuntimeId.Default);
        var owner = new OwnerId(scope, 1, new("ns"), new("owner"));
        var foreign = new OwnerId(new RuntimeScopeToken(RuntimeId.Default), 1, new("ns"), new("owner"));
        var registry = new StateRegistry(scope, 4);
        var name = new SymbolName("value");
        var valid = EncodeInt(7);
        var invalid = EncodedValue.CopyFrom([1, 2, 3]);
        var tooLarge = EncodedValue.CopyFrom(new byte[5]);
        Assert.Throws<ArgumentNullException>(() => registry.Register(owner, name, default!, IntegerState));
        Assert.Throws<ArgumentNullException>(() => registry.Register(owner, name, valid, new(default!)));
        Assert.Throws<ArgumentException>(() => registry.Register(owner, name, invalid, IntegerState));
        Assert.Throws<ArgumentException>(() => registry.Register(owner, name, tooLarge, new(PayloadValidators.AnyBytes)));
        Assert.Throws<ArgumentException>(() => registry.Register(foreign, name, valid, IntegerState));
        Assert.Throws<ArgumentException>(() => registry.Register(owner, default, valid, IntegerState));
        Assert.Equal(0, registry.Count);

        var key = registry.Register(owner, name, valid, IntegerState);
        Assert.Equal(0, key.SlotIndex);
        Assert.Throws<InvalidOperationException>(() => registry.Register(owner, name, valid, IntegerState));
        Assert.Throws<ArgumentException>(() => registry.GrantRead(key, foreign));
        var any = registry.Register(owner, new("any"), EncodedValue.CopyFrom([]), new(PayloadValidators.AnyBytes));
        var store = registry.FreezeAndCreateInitialStore();
        Assert.Throws<InvalidOperationException>(() => registry.Register(owner, new("late"), valid, IntegerState));
        Assert.Throws<InvalidOperationException>(() => registry.GrantRead(key, owner));
        Assert.Throws<InvalidOperationException>(() => registry.FreezeAndCreateInitialStore());
        Assert.Throws<InvalidOperationException>(() => store.Write(key, owner, default!, new Revision(1)));
        Assert.Throws<InvalidOperationException>(() => store.Write(key, owner, invalid, new Revision(1)));
        Assert.Throws<InvalidOperationException>(() => store.Write(any, owner, tooLarge, new Revision(1)));
        Assert.Equal(7, store.Read(key, owner).AsInt());
        Assert.Equal(0, store.Read(any, owner).Length);
        var newer = store.Write(any, owner, invalid, new Revision(1));
        Assert.Equal(3, newer.Read(any, owner).Length);
        Assert.Equal(0, newer.Write(any, owner, EncodedValue.CopyFrom([]), new Revision(2)).Read(any, owner).Length);
    }

    /// <summary>所有者不在显式读者表中仍可读。越权 TryRead、跨实例句柄及任何跨所有者写入均拒绝。</summary>
    [Fact]
    public void StateStoreAndSnapshot_AllowedReadersAndSnapshotImmutability_ShouldHold()
    {
        var scope = new RuntimeScopeToken(new RuntimeId("auth.test"));
        var foreignScope = new RuntimeScopeToken(new RuntimeId("auth.test"));
        OwnerId owner = new(scope, 1, new("ns"), new("owner"));
        OwnerId reader = new(scope, 2, new("ns"), new("reader"));
        OwnerId outsider = new(scope, 3, new("ns"), new("outsider"));
        OwnerId foreign = new(foreignScope, 1, new("ns"), new("owner"));
        StateRegistry registry = new(scope);
        var key = registry.Register(owner, new("secret"), EncodeInt(10), IntegerState);
        var shared = registry.Register(owner, new("shared"), EncodeInt(100), IntegerState);
        var privateKey = registry.Register(owner, new("private"), EncodeInt(9), IntegerState);
        registry.GrantRead(key, reader);
        registry.GrantRead(shared, reader);
        registry.GrantRead(shared, outsider);
        var store = registry.FreezeAndCreateInitialStore();
        Assert.Equal(10, store.Read(key, owner).AsInt());
        Assert.Equal(10, store.Read(key, reader).AsInt());
        Assert.Equal(100, store.Read(shared, outsider).AsInt());
        Assert.False(store.CanRead(privateKey, reader));
        Assert.Throws<UnauthorizedAccessException>(() => store.Read(privateKey, reader));
        var error = Assert.Throws<UnauthorizedAccessException>(() => store.Read(key, outsider));
        Assert.DoesNotContain("secret", error.Message);
        Assert.Throws<UnauthorizedAccessException>(() => store.TryRead(key, outsider, out _, out _));
        Assert.Throws<UnauthorizedAccessException>(() => store.GetLastWriteRevision(key, outsider));
        Assert.Throws<UnauthorizedAccessException>(() => store.Read(key, foreign));
        Assert.Throws<UnauthorizedAccessException>(() => store.Read(shared, foreign));
        Assert.Throws<UnauthorizedAccessException>(() => store.Write(shared, reader, EncodeInt(200), new Revision(1)));
        Assert.Throws<ArgumentException>(() => store.Read(default, owner));
        StateHandle impostor = new(foreignScope, key.SlotIndex, foreign, key.Name);
        Assert.Throws<ArgumentException>(() => store.TryRead(impostor, owner, out _, out _));
        Assert.Throws<ArgumentException>(() => store.Read(new StateHandle(scope, 0, reader, key.Name), owner));

        var old = new StateSnapshot(scope, new LogicalInstant(100), Revision.Zero, store);
        var next = new StateSnapshot(scope, new LogicalInstant(200), new Revision(1),
            store.Write(key, owner, EncodeInt(99), new Revision(1)));
        Parallel.For(0, 1000, _ =>
        {
            Array.Clear(old.Read(key).ToArray());
            Assert.Equal(10, old.Read(key).AsInt());
            Assert.Equal(Revision.Zero, old.GetLastWriteRevision(key));
            Assert.True(next.TryRead(key, out var fresh, out var written));
            Assert.Equal(99, fresh.AsInt());
            Assert.Equal(new Revision(1), written);
        });
    }

    /// <summary>空字节、编码后的空值及无结果分开，非文本输入输出按原始字节保留，非法接纳不耗号。</summary>
    [Fact]
    public void V05_V06_EmptyBinaryNullAndMissingResult_AreDistinct()
    {
        var builder = new KernelRuntimeBuilder(new() { MaxEncodedValueBytes = 4 });
        var owner = builder.RegisterOwner(new("ns"), new("owner"));
        int executed = 0;
        var echo = builder.RegisterTransaction(owner, new("ns"), new("echo"),
            (_, x) => { executed++; return x; }, TransactionPermissions.All,
            new(RejectionPolicy.MustSucceed, PayloadValidators.AnyBytes, PayloadValidators.AnyBytes));
        using var runtime = builder.Build();
        var client = runtime.CreateClient(owner);
        foreach (var invalid in new EncodedValue[] { default!, EncodedValue.CopyFrom(new byte[5]) })
        {
            var failure = runtime.Execute(client, echo, invalid);
            Assert.Equal(ExecuteStatus.Rejected, failure.Status);
            Assert.Null(failure.Result);
            Assert.Null(failure.WorkId);
            Assert.False(failure.HasResult);
            Assert.Equal(Revision.Zero, runtime.Revision);
        }

        Assert.Equal(0, executed);
        foreach (var input in new[] { EncodedValue.CopyFrom([]), EncodedValue.CopyFrom("null"u8), EncodedValue.CopyFrom([0xff, 0xfe]) })
        {
            var success = runtime.Execute(client, echo, input);
            Assert.Equal(ExecuteStatus.Committed, success.Status);
            Assert.True(success.HasResult);
            Assert.NotNull(success.Result);
            Assert.Equal(input.ToArray(), success.Result.ToArray());
        }

        Assert.Equal(3, executed);
    }

    /// <summary>保留非零时间、区间与版本的往返断言，直接使用测试定义的固定宽度二进制协议。</summary>
    [Fact]
    public void BinaryPrimitiveRoundTrip_PreservesNonZeroTimeAndVersion()
    {
        var interval = new LogicalInterval(new LogicalInstant(55), new LogicalInstant(999));
        var revision = new Revision(123);
        var data = EncodedValue.CopyFrom([
            .. BitConverter.GetBytes(interval.Start.Ticks), .. BitConverter.GetBytes(interval.End.Ticks),
            .. BitConverter.GetBytes(revision.Value)]);
        var raw = data.ToArray();
        Assert.Equal(interval, new LogicalInterval(new(BitConverter.ToInt64(raw, 0)), new(BitConverter.ToInt64(raw, 8))));
        Assert.Equal(revision, new Revision(BitConverter.ToInt64(raw, 16)));
    }
}
