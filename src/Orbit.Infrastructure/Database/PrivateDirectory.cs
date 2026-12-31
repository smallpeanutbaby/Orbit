namespace Orbit.Infrastructure.Database;

/// <summary>创建只供运行账号使用的目录。数据库文件沿用系统默认权限，由目录阻止本机其他用户读取。</summary>
public static class PrivateDirectory
{
    /// <summary>目录不存在时创建并只授权给当前用户。已有的目录保持原来的权限，以免影响依赖它的备份任务。</summary>
    public static DirectoryInfo Create(string path) => OperatingSystem.IsWindows()
        ? Directory.CreateDirectory(path)
        : Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

    /// <summary>本机其他用户能否进入目录。能进入就可以按文件名直接打开数据库，不经过登录。</summary>
    public static bool IsExposed(string path) => !OperatingSystem.IsWindows() && Directory.Exists(path) &&
        (File.GetUnixFileMode(path) & UnixFileMode.OtherExecute) != 0;
}
