using System.Data.Common;
using System.Security.Authentication;
using Microsoft.Data.SqlClient;

namespace Orbit.Infrastructure.Database;

/// <summary>区分数据库尚未就绪和连接配置错误。前者等待后可能恢复，后者需要立即报告。</summary>
internal static class ConnectionFailure
{
    /// <summary>网络不通、连接超时或数据库正在启动时返回真。账号、密码和证书错误返回假。</summary>
    public static bool IsTemporary(Exception error)
    {
        // 部分驱动把证书校验失败也归为临时错误，等待不会改变结果。
        for (var cause = error; cause is not null; cause = cause.InnerException)
            if (cause is AuthenticationException) return false;
        return error switch
        {
            // SqlClient 不标记临时错误。-2 为连接超时，4060 为数据库无法打开，重启后恢复数据期间也会返回。
            // 级别 20 及以上表示连接中断，包括网络不通和服务尚未监听。
            SqlException sql => sql.Number is -2 or 4060 || sql.Class >= 20,
            DbException db => db.IsTransient,
            _ => false
        };
    }
}
