using System;
using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Nexus.Memory;

/// <summary>
/// 无界面 headless 合并入口：给 PC 同步服务在“没开 Alife”时直接调用。
/// 复用插件自己的 ImportMemoryPackCore（幂等、事务备份、回滚、语义合并），不重写合并逻辑。
/// </summary>
public static class NexusHeadlessMerge
{
    /// <summary>
    /// 把 pack 合并进指定角色目录。
    /// 角色正在运行（写锁被占用）时返回 Ok=false 且 LockConflict=true，不会只读降级硬合并。
    /// </summary>
    public static NexusPackImportResult Merge(string characterRoot, string packPath)
        => Merge(characterRoot, packPath, null, false, null);

    /// <param name="characterName">角色显示名；不传时用目录名。跨设备存储键不同时靠它做角色校验。</param>
    /// <param name="force">true 时忽略 ImportedPackHashes，强制重走一次合并（冲突会保留双份）。</param>
    /// <param name="logger">不传时静默。</param>
    public static NexusPackImportResult Merge(string characterRoot, string packPath,
        string? characterName, bool force = false, ILogger? logger = null)
        => NexusEngine.MergeHeadless(characterRoot, packPath, characterName, force,
            logger ?? NullLogger.Instance);
}

public sealed partial class NexusEngine
{
    /// <summary>
    /// headless 合并：构造最小引擎 → 拿写锁 → 加载库 → 导入 pack → Flush + 干净关闭释放锁。
    /// 不启动心跳、不处理收件箱、不做官方导入和日常修复。
    /// </summary>
    public static NexusPackImportResult MergeHeadless(string characterRoot, string packPath,
        string? characterName, bool force, ILogger logger)
    {
        var result = new NexusPackImportResult();
        if (string.IsNullOrWhiteSpace(characterRoot) || !Directory.Exists(characterRoot))
        {
            result.Message = "找不到角色目录：" + characterRoot;
            result.Errors.Add(result.Message);
            return result;
        }
        if (string.IsNullOrWhiteSpace(packPath) || !File.Exists(packPath))
        {
            result.Message = "找不到记忆包：" + packPath;
            result.Errors.Add(result.Message);
            return result;
        }

        string name = string.IsNullOrWhiteSpace(characterName)
            ? Path.GetFileName(characterRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            : characterName!.Trim();
        var config = new MemoryNexusConfig
        {
            // headless 只做合并；官方导入/每日备份等日常副作用全部关掉。
            ImportOfficialMemory = false,
            ImportOfficialHistory = false,
            BackupEnabled = false
        };
        NexusEngine engine = new(characterRoot, name, config, logger, () => null, () => true, false)
        {
            headless = true
        };
        // 没显式设环境变量时，复用 PC 的真实设备号（Storage/Device/device.json），
        // 这样冲突副本的 ID/来源标记和正常运行时一致。
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NEXUS_SYNC_DEVICE_ID")))
        {
            string? deviceId = TryReadDeviceId(characterRoot);
            if (!string.IsNullOrWhiteSpace(deviceId) && engine.sync != null)
                engine.sync.DeviceIdOverride = deviceId;
        }
        try
        {
            engine.Initialize();
            if (!engine.Initialized)
            {
                result.LockConflict = engine.LockConflict;
                result.Message = string.IsNullOrWhiteSpace(engine.LastError)
                    ? "headless 初始化失败。"
                    : engine.LastError;
                result.Errors.Add(result.Message);
                return result;
            }
            if (!string.IsNullOrWhiteSpace(engine.store.LoadWarning))
            {
                result.Message = "目标库读取异常，拒绝 headless 合并：" + engine.store.LoadWarning;
                result.Errors.Add(result.Message);
                return result;
            }
            return engine.ImportMemoryPackCore(packPath, force);
        }
        catch (Exception e)
        {
            result.Ok = false;
            result.Message = "headless 合并失败：" + e.Message;
            result.Errors.Add(e.Message);
            logger.LogWarning(e, "记忆中枢：headless 合并失败");
            return result;
        }
        finally
        {
            engine.FinishHeadless();
        }
    }

    static string? TryReadDeviceId(string characterRoot)
    {
        try
        {
            // <Storage>/Character/<角色> → <Storage>/Device/device.json
            var characterDir = new DirectoryInfo(
                characterRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string? storage = characterDir.Parent?.Parent?.FullName;
            if (string.IsNullOrWhiteSpace(storage)) return null;
            string path = Path.Combine(storage!, "Device", "device.json");
            if (!File.Exists(path)) return null;
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("Id", out JsonElement id)
                && !string.IsNullOrWhiteSpace(id.GetString()))
                return id.GetString()!.Trim();
        }
        catch { }
        return null;
    }

    /// <summary>headless 收尾：成功加载过就 Flush + 写干净关闭并释放锁；加载失败则只释放锁。</summary>
    void FinishHeadless()    {
        try
        {
            if (sync == null || !sync.Locked) return;
            if (Initialized)
                CloseSyncSession(Flush());
            else
                sync.ReleaseWriterLock();
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "记忆中枢：headless 收尾失败");
            try { sync?.ReleaseWriterLock(); } catch { }
        }
    }
}
