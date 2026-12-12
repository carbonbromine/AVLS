// ============================================================================
// 模块分层：Test - Runtime.Execution
// 文件职责：用显式测试协议构造值，每次读取独立解码，经过真实接纳、帧和写入校验。
// ============================================================================

using System.Text.Json;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;

namespace Avls.Kernel.Tests.Runtime.Execution;

internal static class TestPayload
{
    internal static EncodedValue Pack<T>(T input) =>
        EncodedValue.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(input));

    internal static T Unpack<T>(this EncodedValue? bytes)
    {
        Assert.NotNull(bytes);
        return JsonSerializer.Deserialize<T>(bytes.ToArray()) ?? throw new JsonException();
    }

    internal static bool Valid<T>(EncodedValue bytes)
    {
        try { return JsonSerializer.Deserialize<T>(bytes.ToArray()) is not null; }
        catch (JsonException) { return false; }
    }

    internal static TransactionHandler ActionOf<T>(Action<TransactionContext, T> action) => (ctx, bytes) =>
    {
        action(ctx, bytes.Unpack<T>());
        return Pack(0);
    };

    internal static TransactionHandler FunctionOf<T, TResult>(Func<TransactionContext, T, TResult> function) =>
        (ctx, bytes) => Pack(function(ctx, bytes.Unpack<T>()));
}
