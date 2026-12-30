using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Orbit.Extensions.Configuration;

/// <summary>
/// 在解析库建立节点树之前逐个检查事件。先引用后定义的别名用作键时，解析库会无限递归，栈溢出会直接结束进程。
/// 引用集合的别名用作键时，比较耗时随层数成倍增长。配置键只能是标量，两种写法都在加载前拒绝。
/// </summary>
internal sealed class YamlGuard(IParser inner) : IParser
{
    // 值表示锚点是否指向标量。
    private readonly Dictionary<AnchorName, bool> _anchors = [];
    // 每层集合一项。映射中交替出现键和值，true 表示下一个节点是键。序列没有键，用 null 表示。
    private readonly Stack<bool?> _levels = new();

    public ParsingEvent? Current => inner.Current;

    public bool MoveNext()
    {
        if (!inner.MoveNext()) return false;
        switch (inner.Current)
        {
            case DocumentStart:
                _anchors.Clear();
                break;
            case MappingEnd or SequenceEnd:
                _levels.Pop();
                break;
            case AnchorAlias alias:
                Enter(_anchors.TryGetValue(alias.Value, out var scalar)
                    ? scalar : throw new FormatException("YAML 别名须引用前文定义的锚点。"));
                break;
            case NodeEvent node:
                Enter(node is Scalar);
                if (!node.Anchor.IsEmpty) _anchors[node.Anchor] = node is Scalar;
                if (node is MappingStart) _levels.Push(true);
                if (node is SequenceStart) _levels.Push(null);
                break;
        }
        return true;
    }

    private void Enter(bool scalar)
    {
        if (!_levels.TryPeek(out var key) || key is null) return;
        if (key.Value && !scalar) throw new FormatException("YAML 键须为非空标量。");
        _levels.Pop();
        _levels.Push(!key.Value);
    }
}
