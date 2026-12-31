# Mind SDK · 插件间的数据契约

[Contracts.cs](Contracts.cs) 定义可序列化的请求和返回记录。该 .NET 9 工程无其他项目依赖。引用它后，调用方仍需通过 Framework 声明每个操作的依赖，由提供方授权。装配示例、失效和审批流程见[外部插件接入手册](../../docs/dev/external_mind_dev_doc.md)。

## 六项写入与三项查询

下表均以 `lc.mind.` 为前缀，参数封装的唯一字段为 `Request`。写入在当前事务中通过 `Invoke` 执行，查询通过 `Query` 执行。所有时间均为模拟时钟的绝对 ticks，截止点本身无效。

| 操作 | 参数封装与内容 | 输出 | 限制 |
|---|---|---|---|
| `propose` | `ProposalArgs(Proposal)` | `WriteAck` | 本通道新编号，修订 1，引用 1 至 4 项确切材料版本 |
| `update` | `ProposalArgs(Proposal)` | `WriteAck` | 同一道题的下一修订，完整替换依据 |
| `withdraw` | `WithdrawArgs(Withdrawal)` | `WriteAck` | 下一修订，仅撤回本来源的一份支持 |
| `material` | `MaterialArgs(Material)` | `WriteAck` | 仅限事实所有者，单值最长 128 个 UTF-16 代码单元 |
| `invalidate` | `InvalidateArgs(Invalidation)` | `WriteAck` | 所有者使指定修订及更早版本失效，包括迟到的事实 |
| `suggest` | `SuggestArgs(Suggestion)` | `WriteAck` | 当前提案修订下的独立连续序号，重要性和紧迫度各为 0 至 100 |
| `problem_status` | `ReadArgs(ReadKey)` | `StatusView` | 只见 `Pending / Closed / Hidden`，不返回原因或答案 |
| `problem_result` | `ReadArgs(ReadKey)` | `ResultView` | 仅 `View` 时可用，答案码、投影修订和有效期均须核验 |
| `context` | `ContextArgs(ContextKey)` | `ContextView` | 只读绑定实例的一项材料，未获准或失效时返回 `Hidden` |

## 声明和调用

仅需要提问的来源可在 `Configure` 内声明以下依赖。

```csharp
builder.RequireCommand<ProposalArgs, WriteAck>("lc.mind.propose");
```

由来源在已授权的事务帧中提交 `Proposal` 类型的 `item`。下例在框架拒绝或未返回结果时停止，业务方可按自己的故障处理策略回滚。

```csharp
var call = ctx.Invoke(new("lc.mind.propose"), new ProposalArgs(item));
if (!call.HasResult) throw new InvalidOperationException(call.Status.ToString());
var receipt = call.Result.ReadAs<WriteAck>();
```

直接身份取自 `ctx.Caller`。`Recorded` 仅确认输入登记或幂等重放，随根事务提交生效。它不代表已求解。`Busy` 可在原期限内用原号和原内容重试。`Conflict` 表示同号同修订内容冲突，`Gap` 表示跳版，`Stale` 表示版本或依据过时。`Denied` 和 `Invalid` 需要分别检查授权和载荷。事实命令回执的 `ProposalNo` 为 0，`Version` 对应材料修订。

## 读取边界

`ReadKey` 使用为该读取者和操作预置的别名、提案编号与提案修订。`ContextKey` 使用别名与目标实例。材料引用 `EvidenceRef` 不包含原值，不赋予查询权。查询也不会消耗反馈或延长有效期。框架可以在操作执行前直接拒绝未授权主体，业务层 `Hidden` 不能解读成否定答案。

另有 `CueView` 用于心理插件 `psy.state.cue` 的无参查询，包含可见性、实例、修订、关注标记和截止时刻。它不含压力原值。普通插件无法通过上述九个操作获得调度、管理、审批或行为执行权限。
