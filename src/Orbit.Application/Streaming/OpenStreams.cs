using Orbit.Application.Clusters;

namespace Orbit.Application.Streaming;

/// <summary>本节点上的 SSE 连接。停机维护或负载不均时分批请客户端改连其他节点，避免同时重连。</summary>
public sealed class OpenStreams
{
    // 每秒迁出 500 条。接收的节点每条连接都要登记并推送一次完整列表。
    private const int BatchSize = 50;
    private static readonly TimeSpan BatchInterval = TimeSpan.FromMilliseconds(100);
    private readonly Lock _gate = new();
    private readonly HashSet<Ticket> _staying = [];
    private readonly CancellationTokenSource _stopped = new();
    private int _leaving, _pending, _batch = BatchSize;
    private bool _moving, _stopping, _draining;

    /// <summary>正在迁出全部连接。此时拒绝新的连接，并在就绪检查中报告不可用。</summary>
    public bool IsDraining { get { lock (_gate) return _draining; } }

    /// <summary>节点停止时取消，仍未离开的连接随之中断。</summary>
    public CancellationToken Stopped => _stopped.Token;

    /// <summary>写入节点记录的连接数。已经安排迁出的部分不计，重复平衡时不会再迁一次。</summary>
    public int Count
    {
        get { lock (_gate) return _draining ? _staying.Count + _leaving : Math.Max(0, _staying.Count - _pending); }
    }

    /// <summary>登记一条连接。正在迁出时返回空，调用方应让客户端改用其他节点。</summary>
    public Ticket? Enter()
    {
        var ticket = new Ticket(this);
        lock (_gate) return !_draining && !_stopped.IsCancellationRequested && _staying.Add(ticket) ? ticket : null;
    }

    /// <summary>执行续约时取得的要求。节点已经开始停止时忽略。</summary>
    public void Follow(NodeOrder order)
    {
        lock (_gate)
        {
            if (_stopping) return;
            if (_draining && !order.Draining) _pending = 0;
            _draining = order.Draining;
            if (_draining) _pending = int.MaxValue;
            else if (order.Move > 0) _pending = Math.Min(order.Move, _staying.Count);
            Start();
        }
    }

    /// <summary>停止之前迁出全部连接，并等待负载均衡发现节点不再就绪。</summary>
    /// <param name="duration">总时长，连接在前八成时间内迁完。</param>
    /// <param name="ct">停止超时后结束等待。</param>
    public async Task DrainAsync(TimeSpan duration, CancellationToken ct)
    {
        lock (_gate)
        {
            _stopping = _draining = true;
            _pending = int.MaxValue;
            _batch = Math.Max(BatchSize, (int)Math.Ceiling(_staying.Count * BatchInterval / (duration * 0.8)));
            Start();
        }
        await Task.Delay(duration, ct);
    }

    /// <summary>中断仍未离开的连接，之后不再接收。</summary>
    public void Stop() => _stopped.Cancel();

    private void Start()
    {
        if (_moving || _pending == 0 || _staying.Count == 0) return;
        _moving = true;
        _ = Task.Run(MoveAsync);
    }

    private async Task MoveAsync()
    {
        while (true)
        {
            Ticket[] batch;
            lock (_gate)
            {
                batch = [.. _staying.Take(Math.Min(_batch, _pending))];
                if (batch.Length == 0)
                {
                    if (!_draining) _pending = 0;
                    _moving = false;
                    return;
                }
                foreach (var ticket in batch) _staying.Remove(ticket);
                _leaving += batch.Length;
                if (!_draining) _pending -= batch.Length;
            }
            foreach (var ticket in batch) ticket.Leave();
            await Task.Delay(BatchInterval);
        }
    }

    private void Exit(Ticket ticket)
    {
        lock (_gate)
            if (!_staying.Remove(ticket)) _leaving--;
    }

    /// <summary>一条连接的登记，连接结束时释放。</summary>
    public sealed class Ticket : IDisposable
    {
        private readonly OpenStreams _owner;
        private readonly CancellationTokenSource _leave = new();

        internal Ticket(OpenStreams owner) => _owner = owner;

        /// <summary>取消后应请客户端改连其他节点。</summary>
        public CancellationToken Leaving => _leave.Token;

        internal void Leave() => _leave.Cancel();

        /// <summary>连接已经结束。</summary>
        public void Dispose() => _owner.Exit(this);
    }
}
