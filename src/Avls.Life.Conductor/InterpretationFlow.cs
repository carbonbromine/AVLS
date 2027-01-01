// ============================================================================
// 模块分层：Domain / Conductor（Avls.Life.Conductor）
// 文件职责：把待解释原话投影到独立语言通道，处理限时、重试、迟到和提交后的原工作核对。
// ============================================================================

using System.Text.Json;
using Avls.Framework;
using Avls.Life.Dm;
using Avls.Life.Mind;

namespace Avls.Life.Conductor;

public sealed partial class MindSession
{
    private MeaningRequest Request()
    {
        var reply = _director.Query(new("lc.dm.meaning_request"));
        if (!reply.HasResult) throw new InvalidOperationException("不能确认是否存在待解释的角色原句。");
        return reply.Result.ReadAs<MeaningRequest>();
    }

    private void ObserveLateFailure()
    {
        if (_driver.Late is { } late) _ = late.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    private async Task<Cycle> InterpretAsync(Observation view, MeaningRequest request, CancellationToken cancellation, ReplySlot? slot)
    {
        // 只等原话依次发布。等待模型时允许下一位提交，语义调用仍可并行进行。
        slot?.Submitted();
        Cycle Failed(string status) => new(status, view.Turn, view.Text, request.Text);
        if (request.Turn != view.Turn) return Failed("Stale");
        if (_interpreter is null) return Failed("MissingInterpreter");
        if (_interpreter is IClarifyingInterpreter && request.Previous is { } previous)
            request = request with { Input = request.Input with { Clarifying = previous } };

        // 1. 调用仅拿到可见选项与意图头部。独立复制数组，服务实现不能覆盖之后要比对的输入证据。
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        Meaning result;
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            var input = request.Input with { Options = [.. request.Input.Options] };
            var call = _interpreter.InterpretAsync(input, deadline.Token);
            _driver.Late = call;
            result = await call.WaitAsync(deadline.Token).ConfigureAwait(false);
            _driver.Late = null;
            deadline.Token.ThrowIfCancellationRequested();
            if (result is null || !result.Fits(request.Input.Options.Length)) return Failed("InvalidMeaning");
        }
        catch (OperationCanceledException)
        {
            ObserveLateFailure();
            return Failed("MeaningCancelled");
        }
        catch (HttpRequestException e)
        {
            return Failed(e.StatusCode is { } code ? $"MeaningHTTP-{(int)code}" : "MeaningNetwork");
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            return Failed("InvalidMeaning");
        }

        // 2. 严格携带请求时的轮号和原句。提交根重新消费窗口并校验序号，期间不持有任何事务或驱动锁。
        if (slot is not null)
        {
            await slot.BeforeMeaning().ConfigureAwait(false);
            if (cancellation.IsCancellationRequested) return Failed("MeaningCancelled");
        }
        var reply = await _director.ExecuteAsync(new("lc.dm.resolve"),
            new { turn = request.Turn, text = request.Text, meaning = result }).ConfigureAwait(false);
        if (reply.Work is { } work && reply.Status is not (CallStatus.Committed or CallStatus.Rejected))
            _driver.Unsettled = new(_director, work);
        return new(reply.Status.ToString(), view.Turn, view.Text, request.Text, new(request.Input, result), view.Verifying);
    }
}
