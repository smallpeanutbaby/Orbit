using System.Text.Json;
using Orbit.Application.Runtime;

namespace Orbit.Infrastructure.Persistence.Rows;

/// <summary>运行设置的数据库行。后续版本增加的字段在旧版本节点上忽略。</summary>
internal sealed record RuntimeRow(string NodeId, string Content, long Revision, long UpdatedAt, string Actor)
{
    internal RuntimeRecord Map() => new(NodeId, JsonSerializer.Deserialize<RuntimeSettings>(Content, JsonSerializerOptions.Web)
        ?? RuntimeSettings.Empty, Revision, UpdatedAt, Actor);
}
