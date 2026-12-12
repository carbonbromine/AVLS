// ============================================================================
// 模块分层：Test - Avls.Kernel.Tests.Foundation.Primitives
// 文件职责：定义可直接检查原始字节的测试协议，所有输入、输出均显式验证。
// ============================================================================

using System.Buffers.Binary;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Runtime.Dispatch;

namespace Avls.Kernel.Tests.Foundation.Primitives;

/// <summary>仅供反例测试使用的四字节小端协议，完整经过注册验证，不引入对象存储或额外派发入口。</summary>
internal static class BinaryFixture
{
    internal static EncodedValue EncodeInt(int value)
    {
        Span<byte> temporary = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(temporary, value);
        return EncodedValue.CopyFrom(temporary);
    }

    internal static bool FourBytes(EncodedValue value) => value.Length == sizeof(int);

    internal static int AsInt(this EncodedValue value)
    {
        Assert.True(FourBytes(value));
        return BinaryPrimitives.ReadInt32LittleEndian(value.ToArray());
    }

    internal static EncodedValue RequiredResult(this InvokeReceipt receipt)
    {
        Assert.Equal(InvokeStatus.Succeeded, receipt.Status);
        Assert.True(receipt.HasResult);
        Assert.NotNull(receipt.Result);
        return receipt.Result;
    }

    internal static StateRegistrationOptions IntegerState { get; } = new(FourBytes);
    internal static TransactionRegistrationOptions RequiredInt { get; } = new(RejectionPolicy.MustSucceed, FourBytes, FourBytes);
    internal static TransactionRegistrationOptions ConsumableInt { get; } = new(RejectionPolicy.Consumable, FourBytes, FourBytes);
}
