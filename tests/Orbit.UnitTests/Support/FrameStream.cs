using System.Text;
using System.Threading.Channels;

namespace Orbit.UnitTests.Support;

/// <summary>内存中的 SSE 响应正文。没有新帧时保持等待，与真实的长连接一致。写入端结束表示服务端断开。</summary>
internal sealed class FrameStream(ChannelReader<string> frames, Action? closed = null) : Stream
{
    private ReadOnlyMemory<byte> _rest;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_rest.IsEmpty)
        {
            if (!await frames.WaitToReadAsync(ct) || !frames.TryRead(out var frame)) return 0;
            _rest = Encoding.UTF8.GetBytes(frame);
        }
        var size = Math.Min(buffer.Length, _rest.Length);
        _rest[..size].CopyTo(buffer);
        _rest = _rest[size..];
        return size;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Interlocked.Exchange(ref closed, null)?.Invoke();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
