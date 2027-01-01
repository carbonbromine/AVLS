// ============================================================================
// 模块分层：Tool / Mind（长时验收）
// 文件职责：在真实框架中用可复现的选择和时间间隔驱动角色，输出供第二种算法逐轮核对的诊断。
// ============================================================================

using System.Text.Json;
using Avls.Life.Mind.Tests;
using static Avls.Life.Mind.Tests.IdentityRig;
using static Avls.Life.Mind.Tests.ValueFormationRig;

// 由 verify_values_long.py 在临时项目中编译。两组只改变记忆期，并反转插件装配顺序。
int life = int.Parse(args[0]);
var profile = CreateProfile(memory: life, periods: 3);
await using var output = new StreamWriter(new FileStream(args[1], FileMode.CreateNew));
await output.WriteLineAsync(JsonSerializer.Serialize(profile));
await using var role = await Two(profile, reverse: life < 9);
const long Hour = TimeSpan.TicksPerHour;
long start = 0;
int turn = 0;

async Task Choose(long now, string choice)
{
    if (now > role.App.Now.Ticks)
    {
        // 额外的中间观察不应造成新的长期印证。
        await role.At((now + role.App.Now.Ticks) / 2);
        _ = role.Values();
        await role.At(now);
    }
    await role.Pick(++turn, choice);
    var view = role.Values();
    var receipt = view.Recent[^1];
    Assert.Equal(turn, role.Count);
    Assert.Equal(turn, view.Last!.Turn);
    Assert.Equal(role.Operation, receipt.Trade.OperationKey);
    Assert.Equal(choice == "try" ? "beta" : "alpha", receipt.Trade.Chosen.Need);
    Assert.Equal("Relieved", receipt.Basis);
    Assert.Equal(1, receipt.Change);
    Assert.Equal(now, receipt.At);
    Assert.Equal(now, view.Last.At);
    Assert.False(view.Last.Guarded);
    Assert.True(view.Recent.Length <= 8);
    Assert.True(Assert.Single(view.Principles).Periods <= 8);
    await output.WriteLineAsync(JsonSerializer.Serialize(view));
}

for (int i = 0; i < 240; i++)
{
    if (i > 0) start += i % 60 == 0 ? 100 * Day : i % 31 == 0 ? 2 * Day + 1 : Day;
    int phase = i % 48;
    // 反复经历单向、及时兼顾、相反方向、时限内外混合的四个阶段。
    string first = phase < 12 || phase >= 36 && i % 2 == 1 ? "try" : "use";
    await Choose(start, first);
    if (phase is >= 12 and < 24 or >= 36)
    {
        long gap = phase < 24
            ? (i % 3) switch { 0 => Gap, 1 => 5 * Hour, _ => 6 * Hour - 1 }
            : (i % 4) switch { 0 => 6 * Hour, 1 => 6 * Hour + 1, 2 => Day - 1, _ => Gap };
        await Choose(start + gap, first == "use" ? "try" : "use");
        if (gap == Day - 1) start += Gap;
    }
}

await role.At(start + 100 * Day);
await output.WriteLineAsync(JsonSerializer.Serialize(role.Values()));
