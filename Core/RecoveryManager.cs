using System.IO;
using System.IO.Enumeration;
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

    private readonly record struct DirEntry(string FullPath, bool IsDirectory, FileAttributes Attributes);

    /// <summary>
    /// 精准处理已知残留文件列表（由 ScanAsync 扫描时零开销收集），避免在百万文件大盘上启动刷新前重复遍历整个磁盘！
    /// </summary>
    public static RecoveryReport RecoverSpecificFiles(
        IEnumerable<string> artifactPaths,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var report = new RecoveryReport();
        var tempFiles = new List<string>();
        var backupFiles = new List<string>();
        var metaFiles = new List<string>();

        foreach (string raw in artifactPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string ext = Win32SafeFile.ToExtendedPath(raw);
            if (!File.Exists(ext)) continue;

            if (ext.EndsWith(Win32SafeFile.TempSuffix, StringComparison.OrdinalIgnoreCase))
                tempFiles.Add(ext);
            else if (ext.EndsWith(Win32SafeFile.BackupSuffix, StringComparison.OrdinalIgnoreCase))
                backupFiles.Add(ext);
            else if (ext.EndsWith(Win32SafeFile.MetaSuffix, StringComparison.OrdinalIgnoreCase))
                metaFiles.Add(ext);
        }

        foreach (string extTemp in tempFiles)
        {
            ct.ThrowIfCancellationRequested();
            DeleteTempArtifact(extTemp, report, log);
        }

        foreach (string extBak in backupFiles)
        {
            ct.ThrowIfCancellationRequested();
            HandleBackupFile(extBak, report, log, ct);
        }

        foreach (string extMeta in metaFiles)
        {
            ct.ThrowIfCancellationRequested();
            DeleteOrphanMeta(extMeta, report);
        }

        return report;
    }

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

        var enumOptions = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
            AttributesToSkip = 0
        };

        var stack = new Stack<string>();
        stack.Push(Path.GetFullPath(rootDirectory));

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string dir = stack.Pop();
            string extDir = Win32SafeFile.ToExtendedPath(dir);

            var metaFiles = new List<string>();
            IEnumerable<DirEntry> entries;
            try
            {
                entries = new FileSystemEnumerable<DirEntry>(
                    extDir,
                    (ref FileSystemEntry e) => new DirEntry(e.ToFullPath(), e.IsDirectory, e.Attributes),
                    enumOptions);
            }
            catch
            {
                continue;
            }

            try
            {
                foreach (var entry in entries)
                {
                    ct.ThrowIfCancellationRequested();

                    if (entry.IsDirectory)
                    {
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        string cleanSub = StripExtendedPrefix(entry.FullPath);
                        string dirName = Path.GetFileName(cleanSub);
                        if (excludeCommonSystemDirs && Win32SafeFile.DefaultExcludedDirNames.Contains(dirName))
                            continue;
                        stack.Push(cleanSub);
                        continue;
                    }

                    string file = entry.FullPath;
                    if (file.EndsWith(Win32SafeFile.TempSuffix, StringComparison.OrdinalIgnoreCase))
                    {
                        DeleteTempArtifact(file, report, log);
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
            }
            catch
            {
                // 跳过无权限目录
            }

            foreach (string meta in metaFiles)
            {
                ct.ThrowIfCancellationRequested();
                DeleteOrphanMeta(meta, report);
            }
        }

        return report;
    }

    private static void DeleteTempArtifact(string extTempFile, RecoveryReport report, Action<string>? log)
    {
        try
        {
            ClearReadOnlyIfNeeded(extTempFile);
            File.Delete(extTempFile);
            report.DeletedTempFiles++;
            string msg = $"[清理临时文件] {StripExtendedPrefix(extTempFile)}";
            report.Details.Add(msg);
            log?.Invoke(msg);
        }
        catch (Exception ex)
        {
            report.Errors++;
            string msg = $"[清理失败] {StripExtendedPrefix(extTempFile)}: {ex.Message}";
            report.Details.Add(msg);
            log?.Invoke(msg);
        }
    }

    private static void DeleteOrphanMeta(string extMeta, RecoveryReport report)
    {
        string prefix = extMeta[..^Win32SafeFile.MetaSuffix.Length];
        if (!File.Exists(prefix + Win32SafeFile.TempSuffix) &&
            !File.Exists(prefix + Win32SafeFile.BackupSuffix))
        {
            try
            {
                ClearReadOnlyIfNeeded(extMeta);
                File.Delete(extMeta);
                report.DeletedMetaFiles++;
            }
            catch { }
        }
    }

    private static void HandleBackupFile(string extBackupFile, RecoveryReport report, Action<string>? log, CancellationToken ct)
    {
        string? originalPath = TryExtractOriginalPath(extBackupFile, Win32SafeFile.BackupSuffix, out string? extMetaPath);
        string displayBackup = StripExtendedPrefix(extBackupFile);

        try
        {
            if (originalPath is null)
            {
                report.PreservedSuspiciousBackups++;
                string msg = $"[安全保留备份] 无法确认对应原文件路径，已保留备份供人工核查：{displayBackup}";
                report.Details.Add(msg);
                log?.Invoke(msg);
                return;
            }

            string extOriginal = Win32SafeFile.ToExtendedPath(originalPath);

            if (!File.Exists(extOriginal))
            {
                File.Move(extBackupFile, extOriginal);
                TryDeleteQuietly(extMetaPath);
                report.RestoredBackups++;
                string msg = $"[自动恢复备份] {displayBackup} -> {originalPath}";
                report.Details.Add(msg);
                log?.Invoke(msg);
                return;
            }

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
