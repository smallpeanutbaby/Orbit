namespace Orbit.Client.Configuration;

/// <summary>正文中第一处匹配的位置。</summary>
/// <param name="Line">从 1 开始的行号。</param>
/// <param name="Text">该行内容，较长时只保留匹配位置附近的部分。</param>
public sealed record ConfigMatch(int Line, string Text)
{
    /// <summary>摘要仅显示行号，避免格式化日志时意外输出正文。</summary>
    public override string ToString() => $"ConfigMatch {{ Line = {Line} }}";
}
