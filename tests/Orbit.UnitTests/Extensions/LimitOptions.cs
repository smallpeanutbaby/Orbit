namespace Orbit.UnitTests.Extensions;

/// <summary>模拟应用的强类型配置，下限和上限可以来自两项不同的配置。</summary>
internal sealed class LimitOptions
{
    public int Size { get; set; } = 10;
    public int Max { get; set; } = 100;
}
