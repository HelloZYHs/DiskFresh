using System.IO;

namespace ColdDataRefresher.Core;

/// <summary>
/// 异常退出后的残留临时/备份文件恢复与清理器。
/// 命名规则：.{原文件名}.{32位hex}.cdrtmp / .{原文件名}.{32位hex}.cdrbak
/// </summary>
public static class RecoveryManager
{
    public static RecoveryReport RecoverAndClean(string rootDirectory, Action<string>? log = null, CancellationToken ct = default)
    {
        var report = new RecoveryReport();
        if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
            return report;

        var stack = new Stack<string>();
        stack.Push(rootDirectory);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string dir = stack.Pop();

            string[] files;
            try
            {
                files = Directory.GetFiles(dir);
            }
            catch
            {
                continue;
            }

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
                        string msg = $"[清理临时文件] {file}";
                        report.Details.Add(msg);
                        log?.Invoke(msg);
                    }
                    catch (Exception ex)
                    {
                        report.Errors++;
                        string msg = $"[清理失败] {file}: {ex.Message}";
                        report.Details.Add(msg);
                        log?.Invoke(msg);
                    }
                }
                else if (file.EndsWith(Win32SafeFile.BackupSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    // .cdrbak 是 ReplaceFileW 产生的原文件备份
                    string? originalPath = TryExtractOriginalPath(file, Win32SafeFile.BackupSuffix);
                    try
                    {
                        if (originalPath is not null && !File.Exists(originalPath))
                        {
                            // 极端异常情况：原路径缺失但备份完好 -> 自动恢复！
                            File.Move(file, originalPath);
                            report.RestoredBackups++;
                            string msg = $"[自动恢复备份] {file} -> {originalPath}";
                            report.Details.Add(msg);
                            log?.Invoke(msg);
                        }
                        else
                        {
                            // 原路径已存在完整的新文件 -> 安全删除旧备份
                            ClearReadOnlyIfNeeded(file);
                            File.Delete(file);
                            report.DeletedBackupFiles++;
                            string msg = $"[清理已完成备份] {file}";
                            report.Details.Add(msg);
                            log?.Invoke(msg);
                        }
                    }
                    catch (Exception ex)
                    {
                        report.Errors++;
                        string msg = $"[处理备份失败] {file}: {ex.Message}";
                        report.Details.Add(msg);
                        log?.Invoke(msg);
                    }
                }
            }

            try
            {
                foreach (string subDir in Directory.GetDirectories(dir))
                {
                    try
                    {
                        var attrs = File.GetAttributes(subDir);
                        if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                        stack.Push(subDir);
                    }
                    catch { }
                }
            }
            catch { }
        }

        return report;
    }

    public static string BuildSiblingTempPath(string originalFilePath, string token, string suffix)
    {
        string dir = Path.GetDirectoryName(originalFilePath) ?? throw new InvalidOperationException("无法获取父目录");
        string fileName = Path.GetFileName(originalFilePath);
        return Path.Combine(dir, $".{fileName}.{token}{suffix}");
    }

    public static string? TryExtractOriginalPath(string siblingPath, string suffix)
    {
        string? dir = Path.GetDirectoryName(siblingPath);
        string name = Path.GetFileName(siblingPath);
        if (dir is null || !name.StartsWith('.') || !name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return null;

        // 去掉开头的 '.' 和结尾的 '.{32位token}{suffix}'
        string body = name.Substring(1, name.Length - 1 - suffix.Length);
        int lastDot = body.LastIndexOf('.');
        if (lastDot <= 0) return null;

        string token = body.Substring(lastDot + 1);
        if (token.Length != 32) return null;

        string origName = body.Substring(0, lastDot);
        return Path.Combine(dir, origName);
    }

    private static void ClearReadOnlyIfNeeded(string path)
    {
        var attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
    }
}
