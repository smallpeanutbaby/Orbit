using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Orbit.Domain.Configuration;

namespace Orbit.Infrastructure.Persistence;

/// <summary>配置正文密钥环。首个密钥用于新写入，其他密钥保留给尚未轮换的历史和审批数据。</summary>
public sealed class ConfigProtection
{
    private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);

    /// <summary>从配置加载逗号分隔的 Base64 AES-256 密钥。只保存密钥指纹到旧表的 digest 列。</summary>
    public ConfigProtection(string? keys)
    {
        if (string.IsNullOrEmpty(keys)) return;
        foreach (var encoded in keys.Split(',', StringSplitOptions.TrimEntries))
        {
            var key = new byte[32];
            if (!Convert.TryFromBase64String(encoded, key, out var length) || length != key.Length)
                throw new InvalidOperationException("Orbit__ConfigKeys 每项应为 32 字节密钥的 Base64 编码。");
            var marker = "g1:" + Convert.ToHexStringLower(SHA256.HashData(key).AsSpan(0, 12));
            if (!_keys.TryAdd(marker, key)) throw new InvalidOperationException("配置正文密钥重复。");
            if (Marker.Length == 0) Marker = marker;
        }
    }

    /// <summary>空标记仅用于未启用加密的新库或历史明文兼容模式。</summary>
    internal string Marker { get; } = "";

    /// <summary>认证附加数据将密文绑定至配置标识、格式、创建时间以及不可变的申请参数。</summary>
    internal static byte[] Binding(string record, string kind, long created, long? baseline = null,
        int? percentage = null, string? author = null, string? targets = null, int? priority = null) =>
        // 后来增加的参数只在使用时才加入，升级前的密文无需改写。
        priority is not (null or Canary.DefaultPriority)
            ? JsonSerializer.SerializeToUtf8Bytes(new { record, kind, created, baseline, percentage, author, targets, priority })
            : targets is null
                ? JsonSerializer.SerializeToUtf8Bytes(new { record, kind, created, baseline, percentage, author })
                : JsonSerializer.SerializeToUtf8Bytes(new { record, kind, created, baseline, percentage, author, targets });

    /// <summary>存储格式为 Base64 编码的 12 字节随机 nonce、16 字节认证标签和密文。</summary>
    internal string? Protect(string? content, byte[] binding)
    {
        if (content is null || Marker.Length == 0) return content;
        var plain = Encoding.UTF8.GetBytes(content);
        try
        {
            var envelope = new byte[28 + plain.Length];
            var nonce = envelope.AsSpan(0, 12);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(_keys[Marker], 16);
            aes.Encrypt(nonce, plain, envelope.AsSpan(28), envelope.AsSpan(12, 16), binding);
            return Convert.ToBase64String(envelope);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    /// <summary>识别早期开发版留下的摘要和空标记。其他未知格式或缺失密钥均中止操作，不回退为明文。</summary>
    internal string Reveal(string content, string marker, byte[] binding, bool migration = false)
    {
        if (marker.Length == 0 || marker.Length == 32 && marker.All(char.IsAsciiHexDigit))
        {
            if (!migration && Marker.Length != 0) throw new InvalidDataException("已加密的业务库出现未迁移的明文配置。");
            return content;
        }
        if (!_keys.TryGetValue(marker, out var key))
            throw new InvalidOperationException("缺少配置正文密钥，请核对 Orbit__ConfigKeys 是否包含旧密钥。");
        var envelope = Convert.FromBase64String(content);
        if (envelope.Length < 28) throw new InvalidDataException("配置密文不完整。");
        var plain = new byte[envelope.Length - 28];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(envelope.AsSpan(0, 12), envelope.AsSpan(28), envelope.AsSpan(12, 16), plain, binding);
            return Encoding.UTF8.GetString(plain);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
