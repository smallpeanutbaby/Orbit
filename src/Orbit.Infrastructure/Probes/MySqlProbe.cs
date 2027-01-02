using System.Globalization;
using System.Net;
using MySqlConnector;
using Orbit.Application.Naming;

namespace Orbit.Infrastructure.Probes;

/// <summary>登录 MySQL 并执行一条查询。每次新建连接，才能发现连接数耗尽和密码失效。</summary>
public sealed class MySqlProbe : IEndpointProbe
{
    private readonly string _connection;
    private readonly string _query;

    /// <summary>查询返回一行且第一列不为 0 时正常，没有结果、为空或为 0 时异常。</summary>
    public MySqlProbe(IPEndPoint endpoint, string username, string password, string? database, string query, int timeoutMs)
    {
        _query = query;
        _connection = new MySqlConnectionStringBuilder
        {
            Server = endpoint.Address.ToString(), Port = (uint)endpoint.Port, UserID = username, Password = password,
            Database = database ?? "", Pooling = false, ApplicationName = "orbit-health",
            ConnectionTimeout = (uint)Math.Max(1, timeoutMs / 1000)
        }.ConnectionString;
    }

    /// <inheritdoc/>
    public async Task<string?> Check(CancellationToken cancel)
    {
        try
        {
            await using var connection = new MySqlConnection(_connection);
            await connection.OpenAsync(cancel);
            await using var command = new MySqlCommand(_query, connection);
            return Passed(await command.ExecuteScalarAsync(cancel)) ? null : "查询结果表示未就绪";
        }
        catch (MySqlException) when (cancel.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancel);
        }
        catch (MySqlException error)
        {
            // 服务端原文可能包含账号和来源地址，只给出可以查询含义的编号。
            return error.ErrorCode == MySqlErrorCode.UnableToConnectToHost ? "无法连接" : $"MySQL {(int)error.ErrorCode}";
        }
    }

    private static bool Passed(object? value) => value switch
    {
        null or DBNull => false,
        bool flag => flag,
        string text => text is not ("" or "0"),
        IConvertible number when number.GetTypeCode() is >= TypeCode.SByte and <= TypeCode.Decimal =>
            number.ToDouble(CultureInfo.InvariantCulture) != 0,
        _ => true
    };
}
