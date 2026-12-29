namespace Orbit.Security;

/// <summary>轮换和撤销必须以管理员上次读取的账号版本为条件。</summary>
internal sealed record AccountVersion(string Version);
