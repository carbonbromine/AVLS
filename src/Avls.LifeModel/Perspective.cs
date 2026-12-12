// ============================================================================
// 模块分层：Domain - 主观视角（Avls.LifeModel）
// 文件职责：把决策者与宿主隔开，只给出本人可知内容和下一步意图的值对象。
// ============================================================================

namespace Avls.LifeModel;

/// <summary>用于角色塑造的五个稳定倾向，均为零至一百的模拟参数。</summary>
/// <param name="Openness">尝试新路线和消遣的意愿。</param>
/// <param name="Diligence">坚持目标、核对和整理物品的习惯。</param>
/// <param name="Sociability">主动找人协作的意愿。</param>
/// <param name="Kindness">愿意借出私人物品、回应同伴的程度。</param>
/// <param name="Sensitivity">对变化和不适的敏感性。</param>
public sealed record Traits(int Openness, int Diligence, int Sociability, int Kindness, int Sensitivity);

/// <summary>常驻角色卡。背景和说话风格都不授予世界访问权限。</summary>
/// <param name="Name">人物称呼。</param>
/// <param name="Identity">职业、价值观和背景。</param>
/// <param name="Goal">本人认同的长期目标。</param>
/// <param name="Voice">一条口吻示例，不是曾经发生的事件。</param>
/// <param name="Traits">稳定行为偏好。</param>
public sealed record Character(string Name, string Identity, string Goal, string Voice, Traits Traits);

/// <summary>装配时录入的前情，只表示人物对过去的记忆。</summary>
/// <param name="Topic">可供检索的主题。</param>
/// <param name="Text">本人记得的事件。</param>
public sealed record Backstory(string Topic, string Text);

/// <summary>长期特质与此刻受经历影响的心境。</summary>
/// <param name="Card">不可由模型改写的初始角色卡。</param>
/// <param name="Stress">会随逻辑时间回落的压力。</param>
/// <param name="Trust">对小组同伴的信赖，借还经历会改变它。</param>
/// <param name="WaterHabit">口渴时就近饮水的习惯强度。</param>
public sealed record Personality(Character Card, int Stress, int Trust, int WaterHabit);

/// <summary>已经进入意识的一次感知，时刻和来源由系统填写。</summary>
/// <param name="At">亲历时刻，单位为逻辑刻度。</param>
/// <param name="Source">本次信号的直接来源。</param>
/// <param name="Signal">已通过筛选的线索。</param>
/// <param name="Text">基于线索生成的主观描述。</param>
public sealed record Observation(long At, string Source, Signal Signal, string Text);

/// <summary>回忆的证据级别，后两项不能用作世界事实。</summary>
public enum MemoryKind
{
    /// <summary>开局已有的个人前情。</summary>
    Background,
    /// <summary>亲自感知的事情，可能已经过时。</summary>
    Episode,
    /// <summary>自己作出的推测或计划。</summary>
    Belief,
    /// <summary>从多段亲历归纳的倾向性印象。</summary>
    Reflection
}

/// <summary>带出处的个人记忆。编号只在自己的记忆簿内递增。</summary>
/// <param name="Id">个人序号，不关联全局审计序列。</param>
/// <param name="At">记忆形成时刻。</param>
/// <param name="Kind">证据类别。</param>
/// <param name="Topic">相关性检索用的语义标签。</param>
/// <param name="Event">感知类别或前情、推测、反思标签。</param>
/// <param name="Text">可能有误的个人表述。</param>
/// <param name="Importance">重要性分数，零至一百。</param>
/// <param name="Sources">形成印象的早期个人序号，可指向已移出窗口的经历。</param>
/// <param name="Reference">来源感知所指的具体对象，不能凭此访问实物。</param>
/// <param name="Where">这段经历中的地点或同伴，当时未知则为空。</param>
public sealed record Memory(long Id, long At, MemoryKind Kind, string Topic, string Event,
    string Text, int Importance, long[] Sources, string Reference = "", string Where = "");

/// <summary>当事人看到的物件，不包含未查明的故障或其他人的行囊。</summary>
/// <param name="Id">可用于选择动作的实例名。</param>
/// <param name="Name">物品显示名。</param>
/// <param name="Purpose">人物认识的用途。</param>
/// <param name="Container">看见它的容器。</param>
/// <param name="Owner">可见归属，公共物资记为 public。</param>
public sealed record SeenItem(string Id, string Name, string Purpose, string Container, string Owner);

/// <summary>公开的地标服务或常规商品报价，独立于此刻是否有货。</summary>
/// <param name="Purpose">可能满足的需要。</param>
/// <param name="FromCents">公开最低价，免费服务为零。</param>
public sealed record Service(string Purpose, int FromCents = 0);

/// <summary>已知地标的常规服务；去到当地才能知道当时的货架和设备状况。</summary>
/// <param name="Id">地点标识。</param>
/// <param name="Name">地标名称。</param>
/// <param name="Services">已知的服务及公开起价。</param>
public sealed record Landmark(string Id, string Name, Service[] Services);

/// <summary>由世界插件裁剪过的近景。</summary>
/// <param name="Place">所在地点标识。</param>
/// <param name="Map">当事人事先认识的地标。</param>
/// <param name="Items">此刻可接触的物件。</param>
/// <param name="Peers">同场可交互的人物称呼。</param>
public sealed record Scene(string Place, Landmark[] Map, SeenItem[] Items, string[] Peers);

/// <summary>离线策略、真人及语言模型共享的全部输入，不含宿主对象、隐藏库存、审计序号或错误概率。</summary>
/// <remarks>每次查询都得到独立的瞬时值。提交需要同一主体、轮次和仍然有效的机会。</remarks>
/// <param name="Actor">本人标识。</param>
/// <param name="Turn">当前认知轮次。</param>
/// <param name="At">观察时的逻辑刻度。</param>
/// <param name="Reason">此刻需要安排下一步的主观原因。</param>
/// <param name="Self">性格和当前心境。</param>
/// <param name="Scene">可见环境。</param>
/// <param name="Cash">本人可查的余额，单位分。</param>
/// <param name="Needs">仍在持续且本人已察觉的需要。旧回忆不会重新激活它们。</param>
/// <param name="Observations">半小时内的最近经历。</param>
/// <param name="Memories">本轮检索得到的有限回忆。</param>
/// <param name="Offers">当前可尝试的动作，不能保证一定成功。</param>
public sealed record Perspective(string Actor, long Turn, long At, string Reason, Personality Self,
    Scene Scene, int Cash, Observation[] Needs, Observation[] Observations, Memory[] Memories, Offer[] Offers);

/// <summary>角色向核心提交的内容。表述只作为可错的信念保存。</summary>
/// <param name="Act">只选一个实际选项。</param>
/// <param name="Belief">简短的个人判断或愿望，可留空。</param>
public sealed record Intent(Act Act, string Belief = "");
