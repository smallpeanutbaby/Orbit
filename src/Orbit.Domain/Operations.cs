namespace Orbit.Domain;

public enum Failure { Invalid, Conflict, Missing, TooLarge }

public sealed class Fault(Failure kind, string message) : Exception(message)
{
    public Failure Kind { get; } = kind;
    public static Fault Invalid(string message) => new(Failure.Invalid, message);
    public static Fault Missing(string message) => new(Failure.Missing, message);
    public static Fault Conflict(string message) => new(Failure.Conflict, message);
}

public sealed record Space(string NamespaceId, string Description);
public sealed record AuditEntry(long Id, string NamespaceId, string Action, string Target,
    string Actor, long CreatedAt, string NodeId);
public sealed record Member(string ClusterId, string NodeId, string Address,
    string Version, long LastSeen, long TimeoutMs, string SessionId)
{
    public bool Alive(long now) => LastSeen > 0 && now - LastSeen < TimeoutMs;
}
public sealed record Deployment(string ClusterId, string NodeId, string Address, string Version,
    string Provider, bool Standalone, LeasePolicy Lease, int NodeHeartbeatMs, int NodeTimeoutMs);
