# Kernel Step 2 Suggestion：紧迫度与唤醒屏障标准化、动态屏障及持续进程槽探索备忘

> **提案状态**：待应用（紧接已完成验收的 [`kernel_step_1_suggestions.md`](./kernel_step_1_suggestions.md)）  
> **涉及模块**：`Avls.Kernel`（`Events/Contracts`、`Events/Gatekeeping`、`Events/Spans`、`Events/EventKernelOptions.cs`）及配套测试 `tests/Avls.Kernel.Tests`  
> **架构红线**：严格坚持 **100% 业务语义失明（Mechanism, Not Policy）**，所有新增档位、修饰器与通道命名均保持纯机制抽象，零生活业务词硬编码。

---

## 建议 1：紧迫度与唤醒屏障的“语义分档 + 档内相对强度”标准化（防数值紊乱）

### 1.1 现状问题
当前实现中存在两处数值防线漏洞与插件开发心智隐患：
1. **`FactEvent` 直发绕过校准**：`PerceptionSample` 走 `UrgencyCalibrator` 有马斯洛五级硬上限，但插件直接调用 `FactBus.PublishAsync(new FactEvent(..., urgency: 0.99))` 时完全跳过校准器；
2. **`SpanStartRequest.WakeupBarrier` 无标尺约束**：插件直接手填 `0.0 ~ 1.0` 裸魔法浮点数，三方插件开发者各自定义标尺极易引发“数值通胀/数值紊乱”（如休闲插件填 `0.95` 屏障锁死一切）。

### 1.2 优化方案（信任开发者语义申报 + 内核唯一标尺映射）
1. **统一“语义分档 + 档内相对强度”申报接口**（彻底对插件隐藏裸全局浮点数）：
   - **紧迫度侧**：插件统一申报 `UrgencyTier`（`Leisure / Affective / Obligation / Survival / Critical`）+ 档内相对强度 `Intensity`（`[0.0, 1.0]` 或离散 `Low / Mid / High`），**`FactEvent` 直发路径与 `PerceptionSample` 路径统一经内核标尺换算封顶**，杜绝绕过；
   - **唤醒屏障侧**：新增纯机制专注/抗干扰档位 **`FocusTier`**（如 `Open / Casual / Standard / Deep / Isolated`）+ 档内相对强度 `Intensity`；
   - **内核唯一标尺线性映射**：每个 `FocusTier` 由内核标尺表定义基准区间 `[TierMin, TierMax]`，换算公式为：
     $$\text{BaseBarrier} = \text{TierMin} + (\text{TierMax} - \text{TierMin}) \times \text{Intensity}$$
2. **治理边界（保持微内核轻量化）**：
   - 采用**信任开发者按语义自觉申报**原则，暂不在内核引入命名空间级权限审批白名单；内核严格确保任何申报值落在对应档位标尺内，从机制层杜绝魔法浮点数导致的无意数值紊乱。

---

## 建议 2：引入动态唤醒屏障机制（基准屏障 + 跨插件语义化 `BarrierModifier`）

### 2.1 现状问题
当前 `MutableSpanSlot.WakeupBarrier` 启动后即只读锁死，`ISpanManager` 亦无运行期调整屏障能力，导致无法表达“持续进程运行变久、抗干扰能力自然衰减，更容易被外部事件打断”等动态特征。

### 2.2 优化方案（如何与“语义分档 + 档内相对强度”无缝衔接）
1. **双轨动态调整模型**：
   - **轨迹 A（进程所有者自调）**：允许持续进程的所属插件（强制校验 `callerNamespace == span.Owner`）在运行中更新自身 `(FocusTier, Intensity)`（或仅微调档内 `Intensity`），由内核标尺重算 `BaseBarrier` 并同步刷新快照；
   - **轨迹 B（跨插件无耦合修饰器 `BarrierModifier`）**：任意插件均可按 `(OwnerNamespace, ModifierKey)` 向内核挂载、更新或卸载屏障偏移修饰器，**完全无需知晓当前主槽运行的是哪个插件的进程**。
2. **修饰器同样坚持语义化（无裸魔法浮点数）**：
   - 外部插件挂载修饰器时**不直接填裸浮点数**，而是申报：
     - **方向（`ModifierDirection`）**：`Lower`（削弱抗干扰 / 更容易被打断）或 `Raise`（增强抗干扰 / 更难被打断）；
     - **强度档位（`ModifierMagnitude`）**：如 `Slight`（轻微）、`Moderate`（中度）、`Strong`（强烈）；
   - 由内核唯一标尺表将每个强度档位翻译为对应偏移量 $\Delta_i$（例如默认 `Slight = 0.05`、`Moderate = 0.12`、`Strong = 0.20`），插件开发者无需了解底层 `0.0 ~ 1.0` 具体数值刻度。
3. **双护栏防多插件叠加失控**：
   - `WakeupArbiter` 每次仲裁时实时计算有效屏障：
     $$\text{EffectiveBarrier} = \text{Clamp}\Big(\text{BaseBarrier} + \text{Clamp}\big(\sum \Delta_i,\; \Delta_{\min}, \Delta_{\max}\big),\; \text{TierFloor},\; \text{TierCeiling}\Big)$$
   - **护栏 1（修饰器总偏移限幅）**：全部活跃修饰器偏移之和强制钳制在安全区间（如 `[-0.30, +0.20]`）内；
   - **护栏 2（档位地板/天花板）**：每个 `FocusTier` 定义允许动态浮动的有效区间 `[TierFloor, TierCeiling]`（例如 `Isolated` 即使叠加多个 `Lower` 修饰器也不会被击穿成 `0.0`，`Casual` 也不会被多个 `Raise` 修饰器锁死成 `1.0`）。

### 2.3 参考标尺表（示例默认值，可由 `EventKernelOptions` 覆写）

| `FocusTier`（纯机制命名） | 基准映射区间 `[TierMin, TierMax]` | 动态护栏 `[TierFloor, TierCeiling]` | 语义说明 |
| :--- | :---: | :---: | :--- |
| `Open` | `[0.00, 0.25]` | `[0.00, 0.40]` | 开放空闲态，几乎不拦截任何软唤醒 |
| `Casual` | `[0.30, 0.45]` | `[0.15, 0.60]` | 轻度投入态，仅过滤微弱低优干扰 |
| `Standard` | `[0.50, 0.65]` | `[0.30, 0.80]` | 常规专注态，屏蔽普通背景干扰，允许疲惫衰减 |
| `Deep` | `[0.70, 0.82]` | `[0.50, 0.90]` | 深度沉浸态，仅高优职责/生理事件可打断 |
| `Isolated` | `[0.85, 0.95]` | `[0.65, 0.95]` | 高度隔离态，仅极端危机/强生理刺激可穿透 |

---

## 开放探索池（暂搁置议题，留待后续专项深化）

### 议题 A：持续进程槽并发与切换模型的纯机制抽象
- **发现的问题**：
  1. 当前 `SpanStartRequest.MutexGroup` 为自由字符串，多插件独立开发时容易命名分散、缺乏统一约束；
  2. 现实中的“并发/同时进行”至少包含三类不同本质：① **物理独占硬互斥**（不可分身，必顶替）；② **后台伴随并行**（不抢主焦点，仅可影响专注修饰）；③ **前景注意力临时插队切换**（原任务保留在岗状态但暂停有效产出、短暂切换到另一前景活动、结束后回切原任务，而非直接判成彻底中断顶替）。
- **核心设计红线**：
  - 坚决剥离“身体、听觉、上班、摸鱼、看剧”等生活模拟语义，**严禁将领域槽位名硬编码进 `Avls.Kernel`**。
- **候选纯 OS 级抽象方向（待定）**：
  1. **受控抽象通道注册表（`SlotChannelRegistry`）**：内核仅管理由宿主初始化注册的抽象资源通道 `(ChannelId, BaseCapacity, CapacityModifiers)`，Span 启动时只能声明占用已注册合法通道与占用量（离散独占槽即容量 `1`，可伸缩带宽即容量 `N`，并向成长/状态插件开放容量动态修饰接口）；
  2. **标准 OS 调度抢占原语**：当目标通道满载时，区分 **`Replace`（顶替终结旧进程）** 与可选的 **`PushSuspend`（压栈暂挂旧进程、新进程结束后自动回切恢复）** 两种纯调度行为。
- **当前状态**：本轮暂不改动现行 `MutexGroup` 实现，保留探索纪要供后续结合业务插件建模需求再专项拍板。

---

## 下轮实施检查清单（Kernel Step 2）

- [ ] 新增 `FocusTier`、相对强度结构与内核唯一标尺映射器（覆盖 `UrgencyTier` 与 `FocusTier`）
- [ ] 将 `FactEvent` 直发路径与 `SpanStartRequest` 纳入统一标尺换算，消除裸 `0.0 ~ 1.0` 魔法数绕过漏洞
- [ ] 为 `ISpanManager` / `SpanManager` 补充 Owner 自调 `(FocusTier, Intensity)` 接口（含 `Owner` 归属权强校验）
- [ ] 引入跨插件无耦合 `BarrierModifier`（`Direction` + `Magnitude` 语义档位）注册/更新/撤销机制，并在 `WakeupArbiter` 接入双护栏动态 `EffectiveBarrier` 计算
- [ ] 补齐全量单元测试（标尺换算、跨插件修饰叠加、双护栏防击穿/防锁死、Owner 自调越权拦截）
- [ ] 执行 `dotnet build -warnaserror` 与 `dotnet test` 验收，并同步更新 `docs/dev/event_system_dev_doc.md`
