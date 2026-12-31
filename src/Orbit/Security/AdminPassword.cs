using System.Security.Cryptography;
using System.Text;
using Orbit.Infrastructure.Database;

namespace Orbit.Security;

/// <summary>没有配置管理员令牌时，为使用 SQLite 的部署生成管理员密码，保存在数据目录中供重启后继续使用。</summary>
internal sealed record AdminPassword(string Value, string Path, bool Created)
{
    /// <summary>与数据库放在一起，共用数据目录的节点会读到相同的密码。</summary>
    internal const string FileName = "admin-password";

    /// <summary>补上缺少的管理员密码。已经配置令牌或关闭认证时返回 null。</summary>
    internal static AdminPassword? Prepare(ServerOptions settings)
    {
        if (!settings.Access.NeedsAdminPassword) return null;
        // 外部数据库的节点通常分布在多台机器上，各自生成会得到不同的密码。
        if (settings.Database.Engine != Engine.SQLite)
            throw new InvalidOperationException("使用外部数据库时必须设置 Orbit__AdminToken，同一集群的各节点使用相同的值。");
        var password = Load(settings.Database.DirectoryPath);
        settings.Access.UseAdminPassword(password.Value);
        return password;
    }

    /// <summary>读取已保存的密码，不存在时生成。多个节点同时首次启动时只有一个写入，其余读取它的结果。</summary>
    internal static AdminPassword Load(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = System.IO.Path.Combine(directory, FileName);
        var created = !File.Exists(path) && Create(path);
        var value = Read(path);
        return Access.IsValid(value) ? new(value, path, created)
            : throw new InvalidOperationException($"管理员密码文件 {path} 的内容无效，须为 24 到 512 个非空白 ASCII 字符。删除该文件后重新启动会生成新密码。");
    }

    // CreateNew 由文件系统保证只有一个进程成功。先写临时文件再改名会互相覆盖，使各节点的密码不同。
    private static bool Create(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using var writer = new StreamWriter(path, Encoding.ASCII, options);
            writer.WriteLine(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));
            return true;
        }
        catch (IOException) when (File.Exists(path))
        {
            return false;
        }
    }

    // 文件为空或被占用，说明另一个节点正在写入。
    private static string Read(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var value = File.ReadAllText(path).Trim();
                if (value.Length > 0 || attempt == 100) return value;
            }
            catch (IOException) when (attempt < 100) { }
            Thread.Sleep(50);
        }
    }
}
