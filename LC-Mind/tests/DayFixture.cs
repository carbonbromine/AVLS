// ============================================================================
// 模块分层：Test / Mind 日程输入（全局命名空间）
// 文件职责：为 A01–A13 和 K01–K04 构造共用事件带，原始读数与验收标签分开保存。
// ============================================================================

/// <summary>单个模拟日的输入参数。各场景使用同一套时间与评分规则。</summary>
/// <param name="Name">报告内区分各组的情境名，不参与规划。</param>
/// <param name="Threshold">普通变化开启门槛，默认 60，合法范围为 1 至 100。</param>
/// <param name="Rate">每段背景声中相同读数的正整数条数，默认 10。</param>
/// <param name="Interval">线索进入后经过的模拟分钟数，零表示关闭空闲回顾。</param>
/// <param name="Quiet">为真时没有外部刺激和等待回复义务，保留需要、承诺与空闲机会。</param>
/// <param name="Fan">风扇第二次观测种类，取 Stopped、Fast 或 Lost。</param>
/// <param name="Screen">为真时采用正常关注筛选，为假时每条普通变化都参与规划。</param>
public sealed record Scenario(string Name, int Threshold = 60, int Rate = 10, int Interval = 120,
    bool Quiet = false, string Fan = "Stopped", bool Screen = true);

/// <summary>同一时刻的一条独立刺激，或一段允许来源合并的相同读数。</summary>
/// <param name="At">当天零时起算的绝对模拟分钟。</param>
/// <param name="Channel">在装配时确定的来源通道，序号按通道递增。</param>
/// <param name="Kind">感知类型，用于区别连续变化、瞬时脉冲、失联和保护。</param>
/// <param name="Value">预设的归一化变化强度，取 0 至 100。</param>
/// <param name="Name">轨迹显示名称，不作为授权或感知强度。</param>
/// <param name="Count">该次交付代表的原始读数数量，默认一条。</param>
/// <param name="Mark">是否计入事后应提问清单，生产感知入口不可见。</param>
public sealed record Sample(int At, string Channel, string Kind, int Value, string Name, int Count = 1, bool Mark = false);

/// <summary>产生固定外部刺激，仅生成输入，不运行认知逻辑或推进时钟。</summary>
/// <remarks>每次生成一个新数组。以分钟为粒度，集成场景负责换算为绝对模拟刻度。</remarks>
public static class DayFixture
{
    /// <summary>组装 07:00 至 23:00 的背景声与指定时刻的独立事件。</summary>
    /// <param name="config">本轮采样频度、风扇状态与静默选项。</param>
    /// <returns>按发生时刻稳定排列的合并输入，安静日返回空数组。</returns>
    public static Sample[] Tape(Scenario config)
    {
        var tape = new List<Sample>();
        if (!config.Quiet)
        {
            // 1. 固定段落强度，仅让采样倍率改变来源侧工作量。
            for (int k = 0; k < 96; ++k)
            {
                int score = (k % 12) switch { 1 => 54, 7 => 66, 10 => 82, _ => 20 + 7 * k % 13 };
                tape.Add(new(420 + k * 10, "ambient", "Level", score,
                    score >= 50 ? "广播变化" : "背景声", config.Rate));
            }
            // 2. 单独保存短脉冲和必要保护，禁止被高频背景声覆盖。
            tape.Add(new(492, "cup", "Fast", 10, "放下水杯"));
            tape.Add(new(515, "fan", "Fast", 20, "风扇运行中"));
            tape.Add(new(516, "fan", config.Fan, config.Fan == "Stopped" ? 74 : 0,
                config.Fan switch { "Lost" => "风扇观测中断", "Fast" => "风扇持续运行", _ => "风扇明确停止" },
                Mark: config.Fan == "Stopped"));
            tape.Add(new(564, "steps", "Pulse", 56, "走廊脚步", 12));
            tape.Add(new(645, "door", "Pulse", 78, "有人敲门", Mark: true));
            tape.Add(new(785, "charge", "Hard", 0, "许可撤销"));
            tape.Add(new(912, "body", "Hard", 0, "容量突降"));
        }
        return tape.OrderBy(x => x.At).ToArray();
    }
}
