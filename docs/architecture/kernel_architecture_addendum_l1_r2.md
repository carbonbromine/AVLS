# AVLS Kernel 架构基线增补说明（Layer 1 R2）

- **状态**：现行有效增补（不覆盖原始基线 [`kernel_architecture_baseline.md`](./kernel_architecture_baseline.md)）
- **依据**：[`docs/dev/layer1_development_guide.md`](../dev/layer1_development_guide.md)（v0.2）
- **基线提交**：`kernel-redesign/layer0@ec68cdc71b9e8bde583e106a5e995133041b5613`

## 增补内容

原始总体架构基线（`v0.1`）在 §3 中将 **L1 — Runtime Foundation** 划分为 4 个职责域：`State`、`Transactions`、`Messaging`、`Scheduling`。

经 Layer 0 验收与 Layer 1 架构设计（v0.1 / v0.2），现将 **L1 — Runtime Foundation** 正式细化为 **5 个职责域**，新增 **Runtime Coordination**：

| 职责域 | 命名空间 | 职责边界 |
|---|---|---|
| `State` | `Avls.Kernel.State` | 类型化状态、独立所有权、直接值/隔离 codec 深度隔离、稳定快照与作用域局部版本 |
| `Transactions` | `Avls.Kernel.Transactions` | 私有草稿、多参与者受限帧、有界可组合候选、局部/最终约束分离、原子提交与回滚、防 ABA 工作身份与排序分离 |
| `Messaging` | `Avls.Kernel.Messaging` | 五类消息语义路由（Query / Command / Participant Invocation / Deferred Command / Fact Record）、强类型参与返回、选择性状态变化驱动与提交记录坐标 |
| `Scheduling` | `Avls.Kernel.Scheduling` | 混合逻辑时间推进语义、区间 `[start, end)`、预测边界与锚定固定采样网格、选择性边界来源与事务化有序工作索引 |
| `Runtime Coordination` | `Avls.Kernel.Runtime` | 唯一单逻辑写者、外部接纳队列与安全边界让渡、边界执行循环、统一提交协调、预算/故障/阻塞恢复与最小静态装配入口（非完整 L3 Hosting） |

### 依赖方向不变

- `L0 (Primitives)` 无任何上层或第三方依赖。
- `State -> L0`。
- `Transactions -> State, L0`（不依赖具体消息路由器或调度器实现）。
- `Messaging -> Transactions, State, L0`。
- `Scheduling -> Transactions, State, L0`。
- `Runtime -> Messaging, Scheduling, Transactions, State, L0`。
- 四层总体边界（L0 / L1 / L2 / L3）、彻底语义失明原则及非 Contracts 纵向分层原则保持不变。
