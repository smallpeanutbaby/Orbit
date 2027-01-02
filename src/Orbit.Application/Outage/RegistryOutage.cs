using System.Runtime.ExceptionServices;
using Orbit.Application.Abstractions;
using Orbit.Application.Clusters;
using Orbit.Application.Streaming;
using Orbit.Domain.Auditing;
using Orbit.Domain.Clusters;
using Orbit.Domain.Common;
using Orbit.Domain.Naming;

namespace Orbit.Application.Outage;

/// <summary>
/// 数据库中断期间由各节点的内存代替数据库登记临时实例。变更和心跳直接发给其他节点，恢复后写回数据库。
/// 只有集群内没有节点能访问数据库，并且能联系上多数节点时才会代替，否则请求照常失败，由客户端改用其他节点。
/// </summary>
public sealed class RegistryOutage
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);
    // 访问其他节点时，对方也要先确认自己的数据库，须比它的等待时间长。
    private static readonly TimeSpan PeerPatience = TimeSpan.FromSeconds(5);
    // 写入最多等其他节点确认多久。超过后继续在后台发送，不让应用的注册超时。
    private static readonly TimeSpan PushTime = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan HelloInterval = TimeSpan.FromSeconds(30);
    // 双方先后启动时，较早的一方还不认识对方。持续这么久仍然联系不上才报告。
    private static readonly TimeSpan StartupAllowance = TimeSpan.FromSeconds(5);
    private const long MaxChanges = 2000;
    private const int ImportSize = 100;
    private const int ImportAttempts = 3;
    private const int MessageChanges = 500;
    private const int MessageBeats = 20_000;
    private const string LeaseActor = "system:lease";

    // 一段时间内能否访问数据库。两种状态交替出现，每次都使用新的对象。
    private sealed class Phase(bool down, long startedAt)
    {
        internal bool Down => down;
        internal long StartedAt => startedAt;
        internal readonly CancellationTokenSource Ended = new();
        // 已经联系过一轮其他节点，可以判断能否代替数据库。
        internal readonly TaskCompletionSource Decided = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly IOrbitStore _store;
    private readonly Deployment _server;
    private readonly OutagePolicy _policy;
    private readonly IPeerLink _link;
    private readonly StreamSignal _signals;
    private readonly TimeProvider _clock;
    private readonly RegistryCopy _copy;
    private readonly PeerGroup _peers;
    private readonly SharedCalls<bool, bool> _probes;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _arrived = new(0, 1);
    private readonly Lock _gate = new();
    private readonly Dictionary<InstanceKey, RegistryChange> _journal = [];
    private readonly HashSet<InstanceKey> _unsaved = [];
    private readonly Dictionary<InstanceKey, long> _beats = [];
    private volatile Phase _phase = new(false, 0);
    private long _aliveAt;
    private long _upAt;
    private long _writtenAt;
    private long _helloAt;
    private long _lastTime;
    private long _rejected;
    private int _failures;
    // 只由后台任务访问。
    private Task<bool>? _probe;

    /// <summary>后台任务开始核对之前，数据库中断时的请求照常失败。</summary>
    public RegistryOutage(IOrbitStore store, Deployment server, OutagePolicy policy, IPeerLink link, StreamSignal signals,
        TimeProvider? clock = null)
    {
        (_store, _server, _policy, _link, _signals, _clock) = (store, server, policy, link, signals, clock ?? TimeProvider.System);
        _copy = new(server.Lease, _clock);
        _peers = new(server.NodeId, Exchange, _clock);
        _probes = new(_ => Check());
        _aliveAt = _writtenAt = _upAt = _clock.GetTimestamp();
    }

    private bool Enabled => _policy is { Enabled: true, Services: true };

    /// <summary>数据库不可用，正在由内存代替。</summary>
    public bool IsServing
    {
        get { lock (_gate) return _phase.Down && Obstacle() is null; }
    }

    /// <summary>当前的情况。</summary>
    public RegistryStatus Status()
    {
        lock (_gate)
            return new(_phase.Down, Obstacle(), _copy.Count, _unsaved.Count, _rejected,
                [.. _peers.All.Where(peer => peer.FailingSince is { } since && _clock.GetElapsedTime(since) >= StartupAllowance).OrderBy(peer => peer.Node.NodeId, StringComparer.Ordinal)
                    .Select(peer => new UnreachablePeer(peer.Node.NodeId, peer.Node.PeerAddress!, peer.Problem))]);
    }

    private string? Obstacle() => _copy.Age is not { } age || age >= _policy.Limit ? "没有可用的登记副本" : _peers.Obstacle(age);

    private bool IsOutage(Exception error) => error is TimeoutException or Fault { Kind: Failure.Unavailable } || _store.IsUnavailable(error);

    /// <summary>本节点已经加入集群，此后可以与其他节点通信，并开始检查数据库能否写入。</summary>
    /// <param name="sessionId">本次启动的标识。</param>
    public void Join(string sessionId)
    {
        lock (_gate) _peers.SessionId = sessionId;
        Written();
    }

    /// <summary>本节点刚刚成功写入过数据库。</summary>
    public void Written()
    {
        Interlocked.Exchange(ref _writtenAt, _clock.GetTimestamp());
        Responded();
    }

    private void Responded() => Interlocked.Exchange(ref _aliveAt, _clock.GetTimestamp());

    // 等待接管上次启动的记录时还没有续约，不能据此判断数据库无法写入。
    private bool Overdue => _peers.SessionId is not null &&
        _clock.GetElapsedTime(Interlocked.Read(ref _writtenAt)).TotalMilliseconds >= _server.OutageAfterMs;

    /// <summary>访问数据库，确认不可用后改用内存中的登记。</summary>
    /// <param name="database">访问数据库，可以安全重复。</param>
    /// <param name="copy">对内存登记执行同样的操作，须同步完成。</param>
    /// <param name="ct">随请求取消。</param>
    /// <exception cref="StorageUnavailableException">数据库不可用，本节点也不能代替它。</exception>
    internal async Task<T> Run<T>(Func<CancellationToken, Task<T>> database, Func<RegistryCopySession, Task<T>> copy, CancellationToken ct)
    {
        if (!Enabled) return await database(ct);
        Exception? cause = null;
        while (true)
        {
            var phase = _phase;
            if (!phase.Down)
            {
                try
                {
                    var value = await DatabaseCall.Run(database, Timeout.InfiniteTimeSpan, _clock, phase.Ended.Token, ct);
                    Responded();
                    return value;
                }
                catch (OperationCanceledException) when (phase.Ended.IsCancellationRequested && !ct.IsCancellationRequested) { continue; }
                catch (Exception error) when (!ct.IsCancellationRequested && IsOutage(error))
                {
                    // 只有这一次访问失败时照常报告，由客户端重试。
                    if (await Confirm(error, ct)) throw;
                    cause = error;
                    continue;
                }
            }
            await phase.Decided.Task.WaitAsync(ct);
            T result;
            RegistryChange[] changes;
            lock (_gate)
            {
                if (_phase != phase) continue;
                if (Obstacle() is not null) throw new StorageUnavailableException(cause);
                var session = new RegistryCopySession(_copy);
                var task = copy(session);
                if (!task.IsCompleted) throw new InvalidOperationException("内存登记的操作须同步完成。");
                result = task.GetAwaiter().GetResult();
                changes = Commit(session);
            }
            if (changes.Length > 0)
            {
                Notify(changes);
                await Push(ct);
            }
            return result;
        }
    }

    // 回调成功后一起生效。
    private RegistryChange[] Commit(RegistryCopySession session)
    {
        foreach (var key in session.Beats)
        {
            _copy.Beat(key, session.Now);
            _beats[key] = session.Now;
        }
        if (session.Changes.Count == 0) return [];
        var time = _lastTime = Math.Max(session.Now, _lastTime + 1);
        foreach (var cover in session.Covers) _copy.Space(cover.Key.Service.NamespaceId).Covers[cover.Key] = cover;
        foreach (var (key, host) in session.Changes)
        {
            var space = _copy.Space(key.Service.NamespaceId);
            if (host is null) space.Remove(key);
            else space.Put(new(host));
            space.Cursor--;
            var action = session.Actions.GetValueOrDefault(Naming.Registry.Target(key)) ?? new("instance.update", "", "");
            Record(_copy.Describe(key, action.Action, action.Actor, time, _server.NodeId));
        }
        return [.. session.Changes.Keys.Select(key => _journal[key])];
    }

    private void Record(RegistryChange change)
    {
        _journal[change.Key] = change;
        _unsaved.Add(change.Key);
        _peers.Enqueue(change.Key);
    }

    private void Notify(IEnumerable<RegistryChange> changes)
    {
        foreach (var space in changes.GroupBy(change => change.Key.Service.NamespaceId))
            _signals.Notify(_server.ClusterId, space.Key,
                [.. space.Select(change => new CommittedChange(space.Key, change.Action, change.Target, change.Time, change.Actor))]);
    }

    // 等其他节点保存后再返回，应用随后访问哪个节点都能看到这次变更。暂时联系不上的节点由后台继续发送。
    private async Task Push(CancellationToken ct)
    {
        Peer[] peers;
        lock (_gate) peers = [.. _peers.All.Where(peer => peer.Connected)];
        try { await Task.WhenAll(peers.Select(peer => peer.Sending.Run(true))).WaitAsync(PushTime, _clock, ct); }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException) { }
    }

    /// <summary>等到下一轮的时刻。发现数据库不可用时提前返回。</summary>
    public Task WaitAsync(TimeSpan interval, CancellationToken ct) => _wake.WaitAsync(interval, ct);

    private void Wake() => Signal(_wake);

    private static void Signal(SemaphoreSlim signal)
    {
        try { signal.Release(); }
        catch (SemaphoreFullException) { }
    }

    /// <summary>
    /// 执行一轮。数据库正常时更新内存中的登记，中断时联系其他节点，恢复后写回数据库。不能并发调用。
    /// </summary>
    public async Task RunRoundAsync(CancellationToken ct)
    {
        if (!_phase.Down)
        {
            try
            {
                await Refresh(ct);
                Greet();
                // 能读取但长时间没有写入成功时，确认能否写入。
                if (!Overdue || await _probes.Run(true).WaitAsync(ct)) return;
            }
            catch (Exception error) when (!ct.IsCancellationRequested && IsOutage(error))
            {
                if (await Confirm(error, ct)) throw;
            }
        }
        var phase = _phase;
        if (phase.Decided.Task.IsCompleted)
        {
            // 数据库没有响应时，检查要等几秒才有结果，期间照常与其他节点交换心跳。
            var probe = _probe ??= _probes.Run(true);
            await Contact(PushTime, ct);
            await ((Task)probe).WaitAsync(PushTime, _clock, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (probe.IsCompleted)
            {
                _probe = null;
                if (await probe && await Recover(ct)) return;
            }
        }
        // 刚中断时先联系其他节点，等待中的请求才能尽快得到处理。
        else
        {
            await Contact(PeerPatience, ct);
            await Listen(phase.StartedAt, ct);
        }
        List<RegistryChange> expired;
        lock (_gate)
        {
            // 全部节点都能联系上之后才开始计算失联时间，联系中断后重新计算。
            _copy.HeardAt = _peers.HeardAt;
            if (!_peers.Complete) _copy.CountFrom = long.MaxValue;
            else if (_copy.CountFrom == long.MaxValue) _copy.CountFrom = _copy.Now;
            expired = Obstacle() is not null ? [] : _copy.RemoveExpired().ConvertAll(key =>
                new RegistryChange(key, null, false, 0, "instance.delete", LeaseActor, _copy.Now, _server.NodeId));
            // 每个节点自行判断到期，不必互相通知。恢复后要从数据库移除，否则它们的租约会随中断一起顺延。
            foreach (var change in expired)
            {
                _journal[change.Key] = change;
                _unsaved.Add(change.Key);
                _beats.Remove(change.Key);
                foreach (var peer in _peers.All) peer.Pending.Remove(change.Key);
            }
        }
        phase.Decided.TrySetResult();
        Notify(expired);
    }

    private async Task Contact(TimeSpan patience, CancellationToken ct)
    {
        Peer[] peers;
        lock (_gate) peers = [.. _peers.All.Where(Supports)];
        try { await Task.WhenAll(peers.Select(peer => peer.Sending.Run(true))).WaitAsync(patience, _clock, ct); }
        catch (TimeoutException) { }
    }

    // 刚中断时等待其他节点的第一条消息，取得它们最后几秒的变更，并确认双方都能收到对方的消息。
    private async Task Listen(long since, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(PushTime, _clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            while (true)
            {
                lock (_gate)
                    if (_peers.All.All(peer => !peer.Connected || peer.Up || peer.HeardAt >= since)) return;
                await _arrived.WaitAsync(stop.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }

    // 平时定期确认节点之间能够连通，不必等到数据库中断才发现网络没有放行。联系不上的节点每轮重试。
    private void Greet()
    {
        var due = _helloAt == 0 || _clock.GetElapsedTime(_helloAt) >= HelloInterval;
        lock (_gate)
            foreach (var peer in _peers.All.Where(peer => Supports(peer) && (due || peer.FailingSince is not null)))
            {
                _ = peer.Sending.Run(true);
                if (due) _helloAt = _clock.GetTimestamp();
            }
    }

    // 更早的版本和没有开启此功能的节点没有登记地址，不必联系。
    private static bool Supports(Peer peer) => peer.Node.PeerAddress is not null;

    // 一次访问失败后确认数据库是否真的不可用。超时不必再查一次，期间有其他访问成功说明只是繁忙。
    private async Task<bool> Confirm(Exception error, CancellationToken ct)
    {
        if (error is not TimeoutException) return await _probes.Run(true).WaitAsync(ct);
        if (IsBusy) return true;
        Enter();
        return false;
    }

    private bool IsBusy => _clock.GetElapsedTime(Interlocked.Read(ref _aliveAt)) < Patience;

    // 合并同时到达的检查。不能访问数据库时立即切换状态，等待数据库的请求随之改用内存。
    private async Task<bool> Check()
    {
        try { await Read(db => Task.FromResult(db.Now), default); }
        catch (Exception error) when (IsOutage(error))
        {
            if (error is TimeoutException && IsBusy) return true;
            Enter();
            return false;
        }
        if (!Overdue) return true;
        // 能读取但长时间不能写入，例如磁盘已满或只连上了只读副本，同样算中断。
        try
        {
            await DatabaseCall.Run(token => _store.Write(_server.ClusterId, "", async db =>
            {
                // 只更新本次启动的记录，不能让已经崩溃的进程看起来仍在运行。
                if (await db.Node(_server.NodeId) is { } node && node.SessionId == _peers.SessionId) await db.SaveNode(node with { LastSeen = db.Now });
                return true;
            }, token), Patience, _clock, default, default);
            Written();
            return true;
        }
        catch (Exception error) when (IsOutage(error))
        {
            Enter();
            return false;
        }
    }

    private void Enter()
    {
        Phase old;
        lock (_gate)
        {
            if (_phase.Down) return;
            old = _phase;
            _peers.Reset(_copy.Now);
            _beats.Clear();
            foreach (var change in _copy.Freeze()) Record(change);
            _phase = new(true, _clock.GetTimestamp());
        }
        // 取消回调会继续执行等待中的请求，不能占用当前线程。
        _ = old.Ended.CancelAsync();
        Wake();
    }

    private async Task Refresh(CancellationToken ct)
    {
        Func<string, ChangeMark?> known;
        lock (_gate) known = _copy.Marks();
        var stamp = _clock.GetTimestamp();
        // 先取变更位置再读内容，内容只会更新。两者分属不同事务，在 SQL Server 上不会与写入互相等待。
        var head = await Read(async db =>
        {
            var (spaces, silent) = (await db.InstanceNamespaces(), await db.SilentInstances());
            var marks = await db.LastChanges([.. spaces]);
            var behind = marks.Where(item => known(item.Key) is { } mark && item.Value != mark && item.Value.Id - mark.Id is > 0 and <= MaxChanges)
                .ToDictionary(item => item.Key, item => known(item.Key)!, StringComparer.Ordinal);
            return new RegistryHead(db.Now, spaces, silent, marks, behind.Count == 0 ? [] : await db.ChangesSince(behind));
        }, ct);
        Dictionary<string, HashSet<(string Group, string Service)>?> plan;
        lock (_gate) plan = _copy.Plan(head);
        var (nodes, contents) = await Read(async db =>
        {
            var nodes = await db.Nodes();
            var contents = new List<RegistryContent>();
            foreach (var (ns, services) in plan)
            {
                var hosts = new List<Instance>();
                if (services is null) hosts = await db.Hosts(ns);
                else foreach (var group in services.GroupBy(service => service.Group))
                    hosts.AddRange(await db.Hosts(ns, group.Key, [.. group.Select(service => service.Service)]));
                contents.Add(new(ns, services is null ? null : [.. services], hosts, await db.Overrides(ns), await db.ServiceSettings(ns)));
            }
            return (nodes, contents);
        }, ct);
        lock (_gate)
        {
            if (_phase.Down) return;
            _copy.Apply(head, contents, stamp);
            _peers.Update(nodes, head.Now, _clock.GetElapsedTime(_upAt).TotalMilliseconds > _server.NodeTimeoutMs);
        }
    }

    private async Task<T> Read<T>(Func<IReadSession, Task<T>> query, CancellationToken ct)
    {
        var value = await DatabaseCall.Run(token => _store.Read(_server.ClusterId, query, token), Patience, _clock, default, ct);
        Responded();
        return value;
    }

    // 写回期间内存继续受理请求，全部写完的同时切换状态，不会遗漏最后到达的变更。
    private async Task<bool> Recover(CancellationToken ct)
    {
        while (true)
        {
            RegistryChange[] batch;
            long mark;
            Phase? ended = null;
            string[] spaces = [];
            lock (_gate)
            {
                batch = _unsaved.Count == 0 ? [] : [.. _unsaved.GroupBy(key => key.Service.NamespaceId).First().Take(ImportSize).Select(Latest)];
                mark = batch.Length == 0 ? 0 : _copy.Space(batch[0].Key.Service.NamespaceId).Mark.Id;
                if (batch.Length == 0)
                {
                    ended = _phase;
                    spaces = [.. _copy.Spaces.Keys];
                    _journal.Clear();
                    _beats.Clear();
                    _copy.Expire();
                    _upAt = _clock.GetTimestamp();
                    _phase = new(false, _upAt);
                }
            }
            if (ended is not null)
            {
                ended.Decided.TrySetResult();
                foreach (var ns in spaces) _signals.Notify(_server.ClusterId, ns);
                Wake();
                return true;
            }
            if (!await Import(batch, mark, ct)) return false;
            lock (_gate)
                foreach (var change in batch)
                    // 写入期间又有新的变更时留到下一批。
                    if (_journal.GetValueOrDefault(change.Key) is not { } latest || latest.Time == change.Time && latest.NodeId == change.NodeId)
                        _unsaved.Remove(change.Key);
        }
    }

    // 心跳时间一直在变化，发送和写回时使用最新的值。
    private RegistryChange Latest(InstanceKey key)
    {
        var change = _journal[key];
        return change.Own is not null && _copy.Find(key) is { } held ? change with { BeatAt = _copy.View(held).LastBeat } : change;
    }

    // 返回假表示数据库仍不可用。个别变更无法保存时放弃它们，不影响其余变更和恢复。
    private async Task<bool> Import(IReadOnlyList<RegistryChange> changes, long mark, CancellationToken ct)
    {
        try
        {
            await RegistryImport.Run(_store, _server.ClusterId, changes, mark, ct);
            Written();
            _failures = 0;
            return true;
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            if (!await _probes.Run(true).WaitAsync(ct)) return false;
            // 其他节点发来的变更由对方重新发送。
            if (!_phase.Down) ExceptionDispatchInfo.Throw(error);
            // 数据库刚恢复时可能还有个别连接失败，先重试整批。
            if (_failures < ImportAttempts)
            {
                _failures++;
                return false;
            }
            if (changes.Count == 1)
            {
                Interlocked.Increment(ref _rejected);
                return true;
            }
            foreach (var change in changes)
                if (!await Import([change], mark, ct)) return false;
            return true;
        }
    }

    // 向一个节点发送它还没有确认的内容，直到全部确认。失败时保留，由下一轮重新发送。
    private async Task<bool> Exchange(Peer peer)
    {
        while (true)
        {
            Member self;
            PeerMessage message;
            lock (_gate)
            {
                if (_peers.Self is not { } own || _peers.Find(peer.Node.NodeId) != peer) return false;
                self = own;
                message = Compose(peer, leaving: false);
            }
            PeerReply? reply = null;
            var problem = "";
            using var limit = new CancellationTokenSource(PeerPatience, _clock);
            try { reply = await _link.Send(self, peer.Node, message, limit.Token); }
            catch (Exception error) { problem = error is OperationCanceledException ? "等待超时" : error.Message; }
            // 对方刚刚恢复，本节点很可能也已恢复，先确认再决定是否停止受理。
            var recovered = reply is { Up: true } && message.Down && await _probes.Run(true);
            if (recovered) Wake();
            lock (_gate)
            {
                (peer.Connected, peer.Checked, peer.Problem) = (reply is not null, true, problem);
                peer.FailingSince = reply is null ? peer.FailingSince ?? _clock.GetTimestamp() : null;
                if (reply is null) return false;
                (peer.Up, peer.Age, peer.Contacts) = (reply.Up && !recovered, TimeSpan.FromMilliseconds(reply.AgeMs), reply.Contacts);
                if (!message.Down) return true;
                foreach (var change in message.Changes)
                    if (_journal.GetValueOrDefault(change.Key) is not { } latest || latest.Time == change.Time) peer.Pending.Remove(change.Key);
                // 最后一毫秒的心跳可能还没有收齐，下次重复发送。
                if (message.Beats.Length > 0) peer.BeatsSent = message.Beats[^1].Time;
                if (message.Changes.Length < MessageChanges && message.Beats.Length < MessageBeats) return true;
            }
        }
    }

    private PeerMessage Compose(Peer peer, bool leaving)
    {
        var down = _phase.Down;
        peer.Pending.RemoveWhere(key => !_journal.ContainsKey(key));
        return new(_server.ClusterId, _server.NodeId, peer.Node.NodeId, ++peer.Sent, down, leaving, down && peer.Pending.Count > MessageChanges,
            down ? [.. peer.Pending.Take(MessageChanges).Select(Latest)] : [],
            down ? [.. _beats.Where(beat => beat.Value >= peer.BeatsSent).OrderBy(beat => beat.Value).Take(MessageBeats)
                .Select(beat => new RegistryBeat(beat.Key, beat.Value))] : []);
    }

    /// <summary>查找可以互相通信的节点，用来核对消息的签名。不是在线节点时返回空。</summary>
    public (Member Self, Member Peer)? Pair(string nodeId)
    {
        lock (_gate) return _peers.Self is { } self && _peers.Find(nodeId) is { } peer ? (self, peer.Node) : null;
    }

    /// <summary>处理其他节点的消息，签名须已经核对。返回时其中的变更已经保存在数据库或内存中。</summary>
    /// <returns>重复的消息返回空。</returns>
    public async Task<PeerReply?> Receive(PeerMessage message, CancellationToken ct)
    {
        long mark;
        lock (_gate)
        {
            if (_peers.Find(message.From) is not { } peer || message.Sequence <= peer.Received) return null;
            peer.Received = message.Sequence;
            if (message.Leaving) _peers.Leave(message.From);
        }
        // 对方可能先发现数据库中断，也可能只是它自己断开，须重新确认。
        var up = !_phase.Down && (!message.Down || await IsUp(ct));
        if (up)
            foreach (var space in message.Changes.GroupBy(change => change.Key.Service.NamespaceId))
            {
                lock (_gate) mark = _copy.Spaces.GetValueOrDefault(space.Key)?.Mark.Id ?? 0;
                foreach (var batch in space.Chunk(ImportSize))
                    try { up = up && await Import(batch, mark, ct); }
                    // 对方仍保留着这些变更，恢复后会自己写回，不能因此当作联系不上本节点。
                    catch (Exception) when (!ct.IsCancellationRequested) { }
            }
        if (!up) Notify(Merge(message));
        lock (_gate)
            if (_peers.Find(message.From) is { } peer)
            {
                // 保存了其中的变更之后才算收到，等待它的请求可以看到对方的登记。变更分成几条发送时，收齐才算。
                if (!message.More) peer.HeardAt = _clock.GetTimestamp();
                _copy.HeardAt = _peers.HeardAt;
                // 双方都要主动发送一次，才能确认两个方向的网络。
                if (!up && !peer.Checked) _ = peer.Sending.Run(true);
            }
        Signal(_arrived);
        lock (_gate)
            return new(_server.NodeId, message.Sequence, up, (long)(_copy.Age ?? TimeSpan.FromDays(1)).TotalMilliseconds, _peers.Contacts);
    }

    // 前一次检查还没有结果时，不必等下一次。本节点期间发现中断就立即返回。
    private async Task<bool> IsUp(CancellationToken ct)
    {
        var phase = _phase;
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(ct, phase.Ended.Token);
        try { return !phase.Down && await _probes.Run(true).WaitAsync(ended.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }

    private RegistryChange[] Merge(PeerMessage message)
    {
        lock (_gate)
        {
            if (!_phase.Down) return [];
            var accepted = message.Changes.Where(change => change.Replaces(_journal.GetValueOrDefault(change.Key)) &&
                _copy.Find(change.Key)?.Host.Ephemeral != false).ToArray();
            foreach (var change in accepted)
            {
                _copy.Accept(change);
                _journal[change.Key] = change;
                _unsaved.Add(change.Key);
                _lastTime = Math.Max(_lastTime, change.Time);
            }
            foreach (var beat in message.Beats) _copy.Beat(beat.Key, beat.Time);
            return accepted;
        }
    }

    /// <summary>中断期间停止节点时告诉其他节点，之后它们不再等待本节点。</summary>
    public async Task LeaveAsync(CancellationToken ct)
    {
        List<(Member Self, Member Peer, PeerMessage Message)> messages = [];
        lock (_gate)
        {
            if (!_phase.Down || _peers.Self is not { } self) return;
            messages.AddRange(_peers.All.Where(peer => peer.Connected).Select(peer => (self, peer.Node, Compose(peer, leaving: true))));
        }
        try { await Task.WhenAll(messages.Select(item => _link.Send(item.Self, item.Peer, item.Message, ct))).WaitAsync(PushTime, _clock, ct); }
        catch (Exception) { }
    }
}
