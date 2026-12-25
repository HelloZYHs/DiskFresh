using System.IO;
using System.Text;

namespace ColdDataRefresher.Core;

public readonly record struct SiblingArtifactPaths(string TempPath, string BackupPath, string? MetaPath);

/// <summary>
/// 异常退出后的残留临时/备份文件恢复与清理器。
/// 命名规则：
/// - 常规文件名（<=220字符）：.{原文件名}.{12位hex}.cdrtmp / .cdrbak（兼容旧版 32 位 hex）
/// - 超长文件名（>220字符）：._cdr_long.{12位hex}.cdrtmp / .cdrbak + 伴随 .cdrmeta（避免触发 NTFS 255 字符文件名上限）
/// </summary>
public static class RecoveryManager
{
    private const string LongNamePrefix = "._cdr_long.";
    private const int SafeInlineFileNameMaxLen = 220;

    public static RecoveryReport RecoverAndClean(
        string rootDirectory,
        Action<string>? log = null,
        CancellationToken ct = default,
        bool excludeCommonSystemDirs = true,
        bool acquireVolumeLock = true)
    {
        var report = new RecoveryReport();
        if (string.IsNullOrWhiteSpace(rootDirectory))
            return report;

        string extRoot = Win32SafeFile.ToExtendedPath(rootDirectory);
        if (!Directory.Exists(extRoot))
            return report;

        using IDisposable? volLock = acquireVolumeLock
            ? Win32SafeFile.AcquireVolumeLock(rootDirectory)
            : null;

        var stack = new Stack<string>();
        stack.Push(Path.GetFullPath(rootDirectory));

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string dir = stack.Pop();
            string extDir = Win32SafeFile.ToExtendedPath(dir);

            string[] files;
            try
            {
                files = Directory.GetFiles(extDir);
            }
            catch
            {
                continue;
            }

            var metaFiles = new List<string>();

            foreach (string file in files)
            {
                ct.ThrowIfCancellationRequested();

                if (file.EndsWith(Win32SafeFile.TempSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    // .cdrtmp 永远是未完成替换的临时副本，直接安全删除
                    try
                    {
                        ClearReadOnlyIfNeeded(file);
                        File.Delete(file);
                        report.DeletedTempFiles++;
                        string msg = $"[清理临时文件] {StripExtendedPrefix(file)}";
                        report.Details.Add(msg);
                        log?.Invoke(msg);
                    }
                    catch (Exception ex)
                    {
                        report.Errors++;
                        string msg = $"[清理失败] {StripExtendedPrefix(file)}: {ex.Message}";
                        report.Details.Add(msg);
                        log?.Invoke(msg);
                    }
                }
                else if (file.EndsWith(Win32SafeFile.BackupSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    HandleBackupFile(file, report, log, ct);
                }
                else if (file.EndsWith(Win32SafeFile.MetaSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    metaFiles.Add(file);
                }
            }

            // 清理已不再有对应 .cdrtmp / .cdrbak 的孤立 .cdrmeta 文件
            foreach (string meta in metaFiles)
            {
                ct.ThrowIfCancellationRequested();
                string prefix = meta[..^Win32SafeFile.MetaSuffix.Length];
                if (!File.Exists(prefix + Win32SafeFile.TempSuffix) &&
                    !File.Exists(prefix + Win32SafeFile.BackupSuffix))
                {
                    try
                    {
                        ClearReadOnlyIfNeeded(meta);
                        File.Delete(meta);
                        report.DeletedMetaFiles++;
                    }
                    catch { }
                }
            }

            try
            {
                foreach (string subDir in Directory.GetDirectories(extDir))
                {
                    ct.ThrowIfCancellationRequested();
                    string cleanSubDir = StripExtendedPrefix(subDir);
                    string dirName = Path.GetFileName(cleanSubDir);
                    if (excludeCommonSystemDirs && Win32SafeFile.DefaultExcludedDirNames.Contains(dirName))
                        continue;

                    try
                    {
                        var attrs = File.GetAttributes(subDir);
                        if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                        stack.Push(cleanSubDir);
                    }
                    catch { }
                }
            }
            catch { }
        }

        return report;
    }

    private static void HandleBackupFile(string extBackupFile, RecoveryReport report, Action<string>? log, CancellationToken ct)
    {
        string? originalPath = TryExtractOriginalPath(extBackupFile, Win32SafeFile.BackupSuffix, out string? extMetaPath);
        string displayBackup = StripExtendedPrefix(extBackupFile);

        try
        {
            if (originalPath is null)
            {
                // 无法解析原文件名的备份绝不盲目删除，保留并告警
                report.PreservedSuspiciousBackups++;
                string msg = $"[安全保留备份] 无法确认对应原文件路径，已保留备份供人工核查：{displayBackup}";
                report.Details.Add(msg);
                log?.Invoke(msg);
                return;
            }

            string extOriginal = Win32SafeFile.ToExtendedPath(originalPath);

            if (!File.Exists(extOriginal))
            {
                // 极端异常情况：原路径缺失但备份完好 -> 自动恢复！
                File.Move(extBackupFile, extOriginal);
                TryDeleteQuietly(extMetaPath);
                report.RestoredBackups++;
                string msg = $"[自动恢复备份] {displayBackup} -> {originalPath}";
                report.Details.Add(msg);
                log?.Invoke(msg);
                return;
            }

            // 原路径与 .cdrbak 同时存在（通常发生在 ReplaceFileW 后删备份前的蓝屏/断电瞬间）：
            // 1. 先检查体积必须完全一致（正常冷数据刷新绝不改变文件大小）
            long origLen = new FileInfo(extOriginal).Length;
            long bakLen = new FileInfo(extBackupFile).Length;
            if (origLen != bakLen || (origLen == 0 && bakLen > 0))
            {
                report.PreservedSuspiciousBackups++;
                string msg = $"[高危保留备份] 原文件 ({ColdFileItem.FormatBytes(origLen)}) 与备份 ({ColdFileItem.FormatBytes(bakLen)}) 大小不一致，疑似断电截断或外部修改，已严禁删除并保留备份：{displayBackup}";
                report.Details.Add(msg);
                log?.Invoke(msg);
                return;
            }

            // 2. 物理直读逐字节 SHA-256 比对：只有原文件与备份内容 100% 一致，才证明新文件未受损并可安全删除 .cdrbak！
            string origHash = Win32SafeFile.ComputeSha256Direct(originalPath, ct, out long origRead, out _);
            string bakHash = Win32SafeFile.ComputeSha256Direct(displayBackup, ct, out long bakRead, out _);
            if (origRead != bakRead || !string.Equals(origHash, bakHash, StringComparison.OrdinalIgnoreCase))
            {
                report.PreservedSuspiciousBackups++;
                string msg = $"[高危保留备份] 原文件与备份 SHA-256 不一致（原={origHash[..12]}，备={bakHash[..12]}），疑似断电数据损坏或外部并发改写，已严禁删除并保留备份：{displayBackup}";
                report.Details.Add(msg);
                log?.Invoke(msg);
                return;
            }

            // 经物理直读 SHA-256 确认原文件 100% 完好无损 -> 安全删除旧备份及伴随元数据
            ClearReadOnlyIfNeeded(extBackupFile);
            File.Delete(extBackupFile);
            TryDeleteQuietly(extMetaPath);
            report.DeletedBackupFiles++;
            string okMsg = $"[校验一致并清理备份] {displayBackup} (SHA-256: {origHash[..12]})";
            report.Details.Add(okMsg);
            log?.Invoke(okMsg);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            report.Errors++;
            string msg = $"[处理备份失败] {displayBackup}: {ex.Message}";
            report.Details.Add(msg);
            log?.Invoke(msg);
        }
    }

    /// <summary>
    /// 为目标文件生成同目录临时文件/备份文件路径；若原文件名超过 220 字符，自动使用短名 + .cdrmeta 侧车文件避免触碰 NTFS 255 字符上限。
    /// </summary>
    public static SiblingArtifactPaths BuildSiblingPaths(string originalFilePath, string token)
    {
        string dir = Path.GetDirectoryName(originalFilePath) ?? throw new InvalidOperationException("无法获取父目录");
        string fileName = Path.GetFileName(originalFilePath);

        if (fileName.Length <= SafeInlineFileNameMaxLen)
        {
            return new SiblingArtifactPaths(
                Path.Combine(dir, $".{fileName}.{token}{Win32SafeFile.TempSuffix}"),
                Path.Combine(dir, $".{fileName}.{token}{Win32SafeFile.BackupSuffix}"),
                null);
        }

        return new SiblingArtifactPaths(
            Path.Combine(dir, $"{LongNamePrefix}{token}{Win32SafeFile.TempSuffix}"),
            Path.Combine(dir, $"{LongNamePrefix}{token}{Win32SafeFile.BackupSuffix}"),
            Path.Combine(dir, $"{LongNamePrefix}{token}{Win32SafeFile.MetaSuffix}"));
    }

    /// <summary>
    /// 写入并刷盘超长文件名的原文件名映射侧车文件 (.cdrmeta)。
    /// </summary>
    public static void WriteLongNameMetaFile(string metaPath, string originalFileName)
    {
        string extMeta = Win32SafeFile.ToExtendedPath(metaPath);
        using var fs = new FileStream(extMeta, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        byte[] bytes = Encoding.UTF8.GetBytes(originalFileName);
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush(flushToDisk: true);
        try { File.SetAttributes(extMeta, FileAttributes.Hidden | FileAttributes.Temporary); } catch { }
    }

    public static string BuildSiblingTempPath(string originalFilePath, string token, string suffix)
    {
        var paths = BuildSiblingPaths(originalFilePath, token);
        if (string.Equals(suffix, Win32SafeFile.TempSuffix, StringComparison.OrdinalIgnoreCase))
            return paths.TempPath;
        if (string.Equals(suffix, Win32SafeFile.BackupSuffix, StringComparison.OrdinalIgnoreCase))
            return paths.BackupPath;

        string dir = Path.GetDirectoryName(originalFilePath) ?? throw new InvalidOperationException("无法获取父目录");
        string fileName = Path.GetFileName(originalFilePath);
        return Path.Combine(dir, $".{fileName}.{token}{suffix}");
    }

    public static string? TryExtractOriginalPath(string siblingPath, string suffix)
        => TryExtractOriginalPath(siblingPath, suffix, out _);

    public static string? TryExtractOriginalPath(string siblingPath, string suffix, out string? extMetaPath)
    {
        extMetaPath = null;
        string cleanPath = StripExtendedPrefix(siblingPath);
        string? dir = Path.GetDirectoryName(cleanPath);
        string name = Path.GetFileName(cleanPath);
        if (dir is null || !name.StartsWith('.') || !name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return null;

        // 1. 超长文件名侧车映射模式：._cdr_long.{token}{suffix}
        if (name.StartsWith(LongNamePrefix, StringComparison.OrdinalIgnoreCase))
        {
            string token = name.Substring(LongNamePrefix.Length, name.Length - LongNamePrefix.Length - suffix.Length);
            if (!IsValidHexToken(token)) return null;

            string candidateMeta = Win32SafeFile.ToExtendedPath(Path.Combine(dir, $"{LongNamePrefix}{token}{Win32SafeFile.MetaSuffix}"));
            if (!File.Exists(candidateMeta)) return null;

            try
            {
                string origName = File.ReadAllText(candidateMeta, Encoding.UTF8).Trim();
                if (string.IsNullOrEmpty(origName) || origName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    return null;
                extMetaPath = candidateMeta;
                return Path.Combine(dir, origName);
            }
            catch
            {
                return null;
            }
        }

        // 2. 常规内联文件名模式：.{原文件名}.{12位或32位hex}{suffix}
        string body = name.Substring(1, name.Length - 1 - suffix.Length);
        int lastDot = body.LastIndexOf('.');
        if (lastDot <= 0) return null;

        string inlineToken = body.Substring(lastDot + 1);
        if (!IsValidHexToken(inlineToken)) return null;

        string originalName = body.Substring(0, lastDot);
        return Path.Combine(dir, originalName);
    }

    private static bool IsValidHexToken(string token)
    {
        if (token.Length != 12 && token.Length != 32) return false;
        foreach (char c in token)
        {
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex) return false;
        }
        return true;
    }

    private static string StripExtendedPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
            return @"\\" + path.Substring(8);
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path.Substring(4);
        return path;
    }

    private static void ClearReadOnlyIfNeeded(string extPath)
    {
        var attrs = File.GetAttributes(extPath);
        if ((attrs & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(extPath, attrs & ~FileAttributes.ReadOnly);
        }
    }

    private static void TryDeleteQuietly(string? extPath)
    {
        if (string.IsNullOrEmpty(extPath)) return;
        try
        {
            if (File.Exists(extPath))
            {
                ClearReadOnlyIfNeeded(extPath);
                File.Delete(extPath);
            }
        }
        catch { }
    }
}
