using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Nexus.Memory;

/// <summary>记忆正文/打包/设备标识共用的轻量完整性工具。</summary>
public static class NexusIntegrity
{
    public static string Sha256Hex(string? text)
        => Hex(SHA256.HashData(Encoding.UTF8.GetBytes(text ?? "")));

    public static string Sha256Hex(byte[]? bytes)
        => Hex(SHA256.HashData(bytes ?? Array.Empty<byte>()));

    public static string FileSha256(string path)
    {
        using FileStream fs = File.OpenRead(path);
        return Hex(SHA256.HashData(fs));
    }

    /// <summary>设备短标记：只留字母数字，取前 4 位；不够就用哈希补齐。</summary>
    public static string DeviceTag(string? deviceId, int length = 4)
    {
        var sb = new StringBuilder();
        foreach (char c in deviceId ?? "")
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        if (sb.Length >= length) return sb.ToString(0, length);
        string hash = Hex(SHA256.HashData(Encoding.UTF8.GetBytes(deviceId ?? "local")));
        return (sb.ToString() + hash).Substring(0, Math.Max(2, length));
    }

    static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
