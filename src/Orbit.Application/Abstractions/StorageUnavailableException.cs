namespace Orbit.Application.Abstractions;

/// <summary>数据库不可用，内存副本中也没有所需数据。调用方应换用其他节点或稍后重试，不能当作数据不存在。</summary>
public sealed class StorageUnavailableException(Exception? cause = null) : Exception("数据存储暂不可用。", cause);
