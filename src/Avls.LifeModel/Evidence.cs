// ============================================================================
// 模块分层：Domain - 复现实验（Avls.LifeModel）
// 文件职责：分离审计记录和人物经历，提供不会受插件遍历或推进分段干扰的离散抽样。
// ============================================================================

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Avls.LifeModel;

/// <summary>领域插件提交的审计记录，不允许自报来源、编号或时刻。</summary>
/// <param name="Actor">受影响的人物。</param>
/// <param name="Kind">可用来检索的事件类别。</param>
/// <param name="Detail">能解释计算和结果的简短说明。</param>
/// <param name="Parents">直接依据的先行事件。零代表初态，入账时移除。</param>
public sealed record Evidence(string Actor, string Kind, string Detail, long[] Parents);

/// <summary>发布后的审计节点。只有可信的应用端可以读取整张因果图。</summary>
/// <param name="Id">同一实例内无跳号的提交顺序。</param>
/// <param name="At">发生时刻，单位为逻辑刻度。</param>
/// <param name="Source">登记时的直接调用插件。</param>
/// <param name="Fact">该插件对自己负责的事实所做的说明。</param>
/// <param name="MemoryId">由本次感知或判断写入的个人记忆号，其他事件为零。仅供审计端反查。</param>
public sealed record Entry(long Id, long At, string Source, Evidence Fact, long MemoryId = 0);

/// <summary>按业务键独立取样。没有共享随机游标，也不使用进程相关的字符串哈希。</summary>
public static class Sampling
{
    /// <summary>固定字节序后取哈希前四字节，返回零至九千九百九十九之间的整数。</summary>
    /// <param name="seed">场景种子。</param>
    /// <param name="stream">包含领域和目标身份的稳定键。</param>
    /// <param name="index">真实发生的尝试序号，同一柜子的库存判定始终使用零。</param>
    /// <returns>可直接与万分比阈值比较的模拟样本。</returns>
    public static int Draw(int seed, string stream, long index = 0)
    {
        var key = FormattableString.Invariant($"{seed}|{stream}|{index}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return (int)(BinaryPrimitives.ReadUInt32BigEndian(hash) % 10_000);
    }
}
