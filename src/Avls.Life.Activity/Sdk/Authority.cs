// ============================================================================
// 模块分层：Domain / Plugin Layer - Activity（Avls.Life.Activity）
// 文件职责：规定容量、授权、事实与专属分配的精确共享类型，业务状态由发布方维护。
// ============================================================================

namespace Avls.Life.Activity;

/// <summary>由容量所有者发布的单角色硬条件。</summary>
/// <param name="Points">可用非负认知点。</param>
/// <param name="Left">左手是否可用。</param>
/// <param name="Right">右手是否可用。</param>
/// <param name="Awake">是否清醒。</param>
/// <param name="Swallow">能否吞咽。</param>
/// <param name="Screen">屏幕是否可见。</param>
/// <param name="Location">业务可识别的位置编号。</param>
public sealed record Capacity(int Points, bool Left, bool Right, bool Awake, bool Swallow, bool Screen, string Location);

/// <summary>受信决定的一项选择，明确目标和收费上限。</summary>
/// <param name="ActionKey">获准的动作键。</param>
/// <param name="Target">固定目标，动作无目标时为空。</param>
/// <param name="MaxFeeFen">非负金额上限，单位为分。</param>
/// <param name="Location">要求的当前位置，空表示不限。</param>
public sealed record Choice(string ActionKey, string? Target = null, long MaxFeeFen = 0, string? Location = null);

/// <summary>决定所有者发布的授权快照，活动插件仅有读权。</summary>
/// <remarks>编号及选择内容须稳定。一次尝试在同根调用所有者占用额度，恢复原会话不重复占用。</remarks>
/// <param name="Id">不可重新解释的决定引用。</param>
/// <param name="Controller">唯一可据此安排的直接调用者。</param>
/// <param name="Choices">获准选择，动作和目标组合唯一。</param>
/// <param name="ExpiresAtTicks">失效绝对时刻，等于此值即失效。</param>
/// <param name="Remaining">尚可启动的次数。</param>
/// <param name="Revoked">已撤回授权时为真。</param>
/// <param name="MayInterrupt">能否临时挤占可中断任务。</param>
/// <param name="MayDegrade">角色是否接受次选模式。</param>
public sealed record Decision(string Id, string Controller, Choice[] Choices, long ExpiresAtTicks, int Remaining,
    bool Revoked = false, bool MayInterrupt = false, bool MayDegrade = false);

/// <summary>事实发布方已允许角色获知的一项正事实。</summary>
/// <param name="Name">在装配清单声明的名称。</param>
/// <param name="Subject">已知对象编号。</param>
/// <param name="Version">从一开始单调增加的版本。</param>
public sealed record Fact(string Name, string Subject, long Version);

/// <summary>业务方拥有的会话快照，投入恢复必须重新核对身份和资格。</summary>
/// <param name="Id">提供者内唯一的会话或受理编号。</param>
/// <param name="OperationKey">创建该会话的尝试编号。</param>
/// <param name="Version">会话变更时递增的正版本。</param>
/// <param name="Eligible">业务条件是否仍允许主动参与。</param>
/// <param name="Completed">成功结束为真，失败结束为假，未决为空。</param>
public sealed record Session(string Id, long OperationKey, long Version, bool Eligible, bool? Completed = null)
{
    /// <summary>提供者愿意告知本人的投入表。连续读数不改变用于通知终态的会话版本。</summary>
    /// <value>空值表示本人无法获知，不能按墙上时钟补齐。</value>
    public EffortReading? Effort { get; init; }

    /// <summary>业务方明确承诺暂停期间保留同一份进度，并最迟在这个逻辑时刻给出终态。</summary>
    /// <value>填写时，业务方也承诺投入表的总量是做完所需的确定投入，暂停期间总量与已投入量均保持稳定。
    /// 只有粗略预测时须留空，不能据估计放弃业务。最后可恢复时刻从期限扣除剩余投入得到。</value>
    public long? FinishBy { get; init; }
}

/// <summary>本人实际参与的逻辑时长和提供者给出的总时长估计。</summary>
/// <param name="Effective">已投入的刻度，未获分配的时间不计入主动行动。</param>
/// <param name="Expected">预期总刻度，未知时为空。不是完成证明。</param>
public sealed record EffortReading(long Effective, long? Expected);

/// <summary>提供者专门授权 Activity 读取的有限证据集。</summary>
/// <param name="Facts">允许建立条件等待的事实。</param>
/// <param name="Sessions">持续或已受理的会话，不包含完整订单。</param>
public sealed record Evidence(Fact[] Facts, Session[] Sessions);

/// <summary>一次分配中实际授予的完整资源向量。</summary>
/// <param name="SessionId">正式会话编号，调用期间为临时尝试标识。</param>
/// <param name="Mode">获准使用的业务模式名。</param>
/// <param name="Points">最低与理想值之间的实际认知点数。</param>
/// <param name="Left">是否独占左手。</param>
/// <param name="Right">是否独占右手。</param>
/// <param name="GrantVersion">该向量上次变化时的单调序号。</param>
public sealed record Grant(string SessionId, string Mode, int Points, bool Left, bool Right, long GrantVersion);

/// <summary>只向对应提供者授权的投入投影，积分时从区间起点读取。</summary>
/// <param name="Items">当前获准的会话集合，缺席即零投入。</param>
public sealed record GrantView(Grant[] Items);
