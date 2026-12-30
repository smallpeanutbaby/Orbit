using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Orbit.Extensions.Configuration;

/// <summary>试算应用中全部随配置更新的选项，找出无法绑定或校验失败的类型。只创建临时对象，不影响应用正在使用的值。</summary>
internal sealed class OptionsProbe
{
    private static readonly MethodInfo Probe = typeof(OptionsProbe).GetMethod(nameof(Create), BindingFlags.NonPublic | BindingFlags.Static)!;
    private volatile Action<IServiceProvider, ISet<string>>[] _probes = [];
    private IServiceProvider? _services;

    /// <summary>一项配置生效后触发。先前因选项校验被拒绝的其他配置，此时可能已经可用。</summary>
    internal event Action? Applied;

    internal void NotifyApplied() => Applied?.Invoke();

    /// <summary>容器建成后接入。services.Configure 和 AddOptions 绑定配置节时，会为每个选项登记变更来源。</summary>
    internal void Attach(IServiceProvider services, IServiceCollection registrations)
    {
        _services = services;
        _probes = registrations.Where(entry => entry.ServiceType is { IsConstructedGenericType: true } type &&
                type.GetGenericTypeDefinition() == typeof(IOptionsChangeTokenSource<>))
            .Select(entry => entry.ServiceType.GenericTypeArguments[0]).Distinct()
            .Select(type => Probe.MakeGenericMethod(type).CreateDelegate<Action<IServiceProvider, ISet<string>>>()).ToArray();
    }

    /// <summary>宿主退出时容器先于配置源释放，不再试算。</summary>
    internal void Detach() => _probes = [];

    /// <summary>按当前线程读到的配置创建选项，返回创建失败的选项名称。</summary>
    internal IReadOnlySet<string> FindBroken()
    {
        var broken = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var probe in _probes) probe(_services!, broken);
        }
        // 没有先停止宿主就释放容器时，应用已不再读取选项。
        catch (ObjectDisposedException) { broken.Clear(); }
        return broken;
    }

    private static void Create<T>(IServiceProvider services, ISet<string> broken) where T : class
    {
        foreach (var name in services.GetServices<IOptionsChangeTokenSource<T>>().Select(source => source.Name ?? Options.DefaultName).Distinct())
            try { services.GetRequiredService<IOptionsFactory<T>>().Create(name); }
            // 应用的绑定和校验代码可能抛出任意异常，读取选项时都会失败。
            catch (Exception) { broken.Add(name.Length == 0 ? typeof(T).Name : $"{typeof(T).Name}({name})"); }
    }
}
