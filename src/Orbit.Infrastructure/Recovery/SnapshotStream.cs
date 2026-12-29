using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace Orbit.Infrastructure.Recovery;

/// <summary>按行封装加密快照。每帧认证文件标识与帧序号，读取方必须核对结束帧和文件长度。</summary>
internal sealed class SnapshotStream : IDisposable
{
    private const int MaxFrame = 8 * 1024 * 1024;
    private readonly Stream _file;
    private readonly AesGcm _cipher;
    private readonly byte[] _context = new byte[24];
    private long _index;

    internal SnapshotStream(Stream file, byte[] key, bool writing)
    {
        _file = file;
        _cipher = new AesGcm(key, 16);
        var id = _context.AsSpan(0, 16);
        if (writing)
        {
            RandomNumberGenerator.Fill(id);
            file.Write(id);
        }
        else file.ReadExactly(id);
    }

    // 头部为长度、随机 nonce 和 GCM 认证标签；不在进程内累计整个数据库。
    internal void Write<T>(T value)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(value);
        try
        {
            if (plain.Length > MaxFrame) throw new InvalidDataException("备份单行超出限制。");
            Span<byte> header = stackalloc byte[32];
            BinaryPrimitives.WriteInt32BigEndian(header, plain.Length);
            RandomNumberGenerator.Fill(header[4..16]);
            var cipher = new byte[plain.Length];
            _cipher.Encrypt(header[4..16], plain, cipher, header[16..], Next());
            _file.Write(header);
            _file.Write(cipher);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal T Read<T>()
    {
        Span<byte> header = stackalloc byte[32];
        _file.ReadExactly(header);
        var size = BinaryPrimitives.ReadInt32BigEndian(header);
        if (size is <= 0 or > MaxFrame) throw new InvalidDataException("快照帧长度异常。");
        var cipher = new byte[size];
        _file.ReadExactly(cipher);
        var plain = new byte[size];
        try
        {
            _cipher.Decrypt(header[4..16], cipher, header[16..], plain, Next());
            return JsonSerializer.Deserialize<T>(plain) ?? throw new InvalidDataException("快照帧为空。");
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private byte[] Next()
    {
        BinaryPrimitives.WriteInt64BigEndian(_context.AsSpan(16), _index++);
        return _context;
    }

    public void Dispose() => _cipher.Dispose();
}
