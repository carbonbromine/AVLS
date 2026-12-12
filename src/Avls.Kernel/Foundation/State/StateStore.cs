// ============================================================================
// 模块分层：K0 - Avls.Kernel.Foundation.State
// 文件职责：在共享不可变映射中校验每次读写身份、单值大小及内容，禁止未验证写入进入草稿。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Foundation.Primitives;

namespace Avls.Kernel.Foundation.State;

/// <summary>一个不可变槽位，值与写入版本一起替换，禁止把空引用当成有效数据。</summary>
internal readonly record struct StateCell(EncodedValue Value, Revision LastWriteRevision);

/// <summary>持久化映射只复制被改写的路径，其余节点、不可变载荷与冻结的授权描述符均可共享。</summary>
internal sealed class StateStore(StateRegistry registry, ImmutableDictionary<int, StateCell> cells)
{
    internal RuntimeScopeToken Scope => registry.Scope;

    internal StateStore Write(StateHandle key, OwnerId writer, EncodedValue value, Revision pendingRevision)
    {
        // 1. 按完整句柄而非裸槽位鉴别身份。只读授权不参与写入检查。
        var descriptor = registry.Resolve(key);
        if (writer != key.Owner)
        {
            throw new UnauthorizedAccessException("State write denied.");
        }

        // 2. 在替换单元之前执行长度与绑定验证。违反契约时草稿保持原值，上层会话负责投毒。
        if (!Scope.Validate(value, registry.MaxBytes, descriptor.Validator))
        {
            throw new InvalidOperationException("Invalid state value.");
        }

        return new StateStore(registry, cells.SetItem(key.SlotIndex, new StateCell(value, pendingRevision)));
    }

    internal bool CanRead(StateHandle key, OwnerId? reader) => registry.Resolve(key).CanRead(reader);

    internal EncodedValue Read(StateHandle key, OwnerId? reader) =>
        TryRead(key, reader, out var value, out _) ? value : throw new InvalidOperationException("Missing state.");

    internal bool TryRead(StateHandle key, OwnerId? reader, out EncodedValue value, out Revision lastWriteRevision)
    {
        // 1. 先鉴权再探测槽位。权限与作用域违规不能被 Try 前缀吞掉，也不在错误中嵌入私有名称。
        if (!CanRead(key, reader))
        {
            throw new UnauthorizedAccessException("State read denied.");
        }

        // 2. 冻结根通常总是包含对应单元，仅真正缺失时返回 false，输出参数此时无业务意义。
        if (!cells.TryGetValue(key.SlotIndex, out var cell))
        {
            value = EncodedValue.CopyFrom([]);
            lastWriteRevision = Revision.Zero;
            return false;
        }

        value = cell.Value;
        lastWriteRevision = cell.LastWriteRevision;
        return true;
    }

    internal Revision GetLastWriteRevision(StateHandle key, OwnerId? reader)
    {
        TryRead(key, reader, out _, out var revision);
        return revision;
    }
}
