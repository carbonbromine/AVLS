// ============================================================================
// 模块分层：Test / 60 Hz 实时节拍
// 文件职责：使用独立高分辨率等待句柄对齐绝对截止点。计时基于真实单调时钟，不修改系统计时设置。
// ============================================================================

using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace IntegrationTests;

internal sealed class FrameTimer : IDisposable
{
    [DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", SetLastError = true)]
    private static extern SafeWaitHandle MakeTimer(nint attributes, nint name, uint flags, uint access);
    [DllImport("kernel32.dll", EntryPoint = "SetWaitableTimer", SetLastError = true)]
    private static extern bool ArmTimer(SafeWaitHandle handle, ref long due, int period, nint callback, nint arg, bool resume);
    [DllImport("kernel32.dll", EntryPoint = "WaitForSingleObject", SetLastError = true)]
    private static extern uint Wait(SafeWaitHandle handle, uint timeout);

    private readonly SafeWaitHandle _timer = MakeTimer(0, 0, 2, 0x100002);

    internal void Until(long stamp)
    {
        const long units = TimeSpan.TicksPerSecond;
        long frequency = Stopwatch.Frequency;
        long left = stamp - Stopwatch.GetTimestamp();
        if (left <= 0) return;
        if (!_timer.IsInvalid && left > frequency / 1000)
        {
            long due = -(left * units / frequency - 7500);
            if (!ArmTimer(_timer, ref due, 0, 0, 0, false) || Wait(_timer, 500) != 0)
                throw new InvalidOperationException("高精度计时器未按期返回");
        }
        while (Stopwatch.GetTimestamp() < stamp) Thread.SpinWait(32);
    }
    internal bool HighResolution => !_timer.IsInvalid;
    public void Dispose() => _timer.Dispose();
}
