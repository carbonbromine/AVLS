// ============================================================================
// 模块分层：Domain / Body（Avls.Life.Body）
// 文件职责：隔离虚拟生理规则。用整数定点积分和相同的分段条件求解下一次变化。
// ============================================================================

using Avls.Life.Activity;

namespace Avls.Life.Body;

/// <summary>角色在进入模拟前的身体状态。所有量均是虚构量表，不能用于健康判断。</summary>
/// <param name="Water">可用水分，零至一千。</param>
/// <param name="Energy">可用能量，零至一千。</param>
/// <param name="Pressure">睡眠压力，零至九百九十九。</param>
/// <param name="Strain">冷热环境造成的累积负担，零至一千。</param>
public sealed record BodySeed(int Water, int Energy, int Pressure, int Strain = 0);

/// <summary>身体真实存量。前六个量以每单位六亿刻度保存，防止每次推进都舍入到整分钟。</summary>
/// <param name="Water">已经吸收的水分。</param>
/// <param name="Energy">已经吸收的能量。</param>
/// <param name="PendingWater">待吸收水分。</param>
/// <param name="PendingEnergy">待吸收能量。</param>
/// <param name="Pressure">睡眠压力。</param>
/// <param name="Strain">冷热累积负担。</param>
/// <param name="IngestedWater">实际摄入的水分累计，单位为完整模拟量。</param>
/// <param name="IngestedEnergy">实际摄入的能量累计，单位为完整模拟量。</param>
public sealed record Physiology(long Water, long Energy, long PendingWater, long PendingEnergy,
    long Pressure, long Strain, long IngestedWater, long IngestedEnergy);

/// <summary>供调度侧核对身体、能力和区间输入。绝不直接提供给角色或解释模型。</summary>
/// <param name="State">累计身体状态。</param>
/// <param name="Capacity">此时生效的动作能力。</param>
/// <param name="Workload">此时实际分配形成的匿名强度。</param>
/// <param name="Resting">短休是否确实获得持续分配。</param>
public sealed record BodyView(Physiology State, Capacity Capacity, int Workload, bool Resting);

/// <summary>数值演化只读取区间起点。环境变化、获配和补给都从下一段开始改变速率。</summary>
internal static class Metabolism
{
    internal const long Unit = TimeSpan.TicksPerMinute;
    internal const long Max = 1000 * Unit;
    internal const long Meal = 450 * Unit;
    private const int DrinkRate = 12, FoodRate = 8;

    internal static Physiology Initial(BodySeed seed)
    {
        ArgumentNullException.ThrowIfNull(seed);
        if (seed.Water is < 0 or > 1000 || seed.Energy is < 0 or > 1000 ||
            seed.Pressure is < 0 or >= 1000 || seed.Strain is < 0 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(seed), "初始生理量越界。");
        return new(seed.Water * Unit, seed.Energy * Unit, 0, 0, seed.Pressure * Unit, seed.Strain * Unit, 0, 0);
    }

    // 同一组分界同时控制感受、容量和精确切段。等于分界值时归入右边一档。
    private static readonly long[] WaterBands = [200 * Unit, 450 * Unit];
    private static readonly long[] EnergyBands = [180 * Unit, 420 * Unit];
    private static readonly long[] FatigueBands = [240 * Unit, 480 * Unit, 650 * Unit, 850 * Unit, Max];
    private static readonly long[] ExposureBands = [120 * Unit, 300 * Unit];
    internal static int Thirst(Physiology p) => WaterBands.Count(x => p.Water < x);
    internal static int Hunger(Physiology p) => EnergyBands.Count(x => p.Energy < x);
    internal static int Fatigue(Physiology p) => FatigueBands.Count(x => p.Pressure >= x);
    internal static int Discomfort(Physiology p) => ExposureBands.Count(x => p.Strain >= x);
    internal static bool Full(Physiology p) => p.PendingWater + p.PendingEnergy > Meal;

    internal static Capacity Project(Physiology p, bool awake, string location, int grams)
    {
        int loss = (Thirst(p) == 2 ? 30 : 0) + (Hunger(p) == 2 ? 25 : 0) +
            (Fatigue(p) switch { >= 4 => 30, 3 => 15, _ => 0 }) + 10 * Discomfort(p) +
            Math.Min(20, grams / 1000 * 5);
        // 严重不适会挤掉高投入事务，仍允许基本的自理和求助。睡眠时没有主动执行能力。
        return new(awake ? Math.Max(20, 100 - loss) : 0, awake, awake, awake, awake && !Full(p), awake, location);
    }

    internal readonly record struct Rates(int WaterCost, int EnergyCost, int Pressure, int Strain);

    internal static Rates Flow(int climate, int grams, bool quiet, int load, bool sleeping, bool resting)
    {
        int burden = sleeping || resting ? 0 : Math.Min(3, grams / 1000);
        int effort = sleeping ? 0 : load;
        int water = (sleeping ? 1 : 2) + Math.Max(0, climate) + effort / 40 + burden;
        // 能量消耗封顶。消化中若高负荷导致存量下降、失去分配后又回升，
        // 同一门槛两侧可能每个刻度交替停工与复工。吸收期内只允许持平或上升。
        int energy = Math.Min(FoodRate, 1 + Math.Max(0, -climate) + effort / 30 + burden);
        int pressure = sleeping ? (quiet ? -3 : -2) : resting && effort == 0 ? (quiet ? -12 : -6) :
            1 + effort / 30 + burden;
        return new(water, energy, pressure, climate == 0 ? -4 : Math.Abs(climate));
    }

    // 吸收速率是 Unit 的约数，每份摄入是整单位。消化完毕必落在整数刻度上，且会强制切段。
    internal static Physiology Evolve(Physiology p, Rates r, long ticks)
    {
        static long Limit(long x) => Math.Clamp(x, 0, Max);
        long water = Math.Min(p.PendingWater, DrinkRate * ticks);
        long energy = Math.Min(p.PendingEnergy, FoodRate * ticks);
        return p with
        {
            Water = Limit(p.Water + water - r.WaterCost * ticks),
            Energy = Limit(p.Energy + energy - r.EnergyCost * ticks),
            PendingWater = p.PendingWater - water,
            PendingEnergy = p.PendingEnergy - energy,
            Pressure = Limit(p.Pressure + r.Pressure * ticks),
            Strain = Limit(p.Strain + r.Strain * ticks)
        };
    }

    internal static long Next(Physiology p, Rates r, long sleepLeft)
    {
        long next = sleepLeft > 0 ? sleepLeft : long.MaxValue;
        void Boundary(long delta)
        {
            if (delta > 0) next = Math.Min(next, delta);
        }
        void Cross(long level, int speed, long[] limits)
        {
            foreach (long limit in limits)
            {
                if (speed > 0 && level < limit) Boundary((limit - level + speed - 1) / speed);
                if (speed < 0 && level >= limit) Boundary((level - limit) / -speed + 1);
            }
        }
        int water = p.PendingWater > 0 ? DrinkRate : 0;
        int energy = p.PendingEnergy > 0 ? FoodRate : 0;
        if (water > 0) Boundary(p.PendingWater / water);
        if (energy > 0) Boundary(p.PendingEnergy / energy);
        if (Full(p)) Boundary((p.PendingWater + p.PendingEnergy - Meal + water + energy - 1) / (water + energy));
        Cross(p.Water, water - r.WaterCost, WaterBands);
        Cross(p.Energy, energy - r.EnergyCost, EnergyBands);
        Cross(p.Pressure, r.Pressure, FatigueBands);
        Cross(p.Strain, r.Strain, ExposureBands);
        return next;
    }
}
