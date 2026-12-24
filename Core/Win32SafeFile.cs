using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace ColdDataRefresher.Core;

public static class Win32SafeFile
{
    public const string TempSuffix = ".cdrtmp";
    public const string BackupSuffix = ".cdrbak";

    private const uint REPLACEFILE_WRITE_THROUGH = 0x00000001;
    private const uint REPLACEFILE_IGNORE_MERGE_ERRORS = 0x00000002;
    private const uint REPLACEFILE_IGNORE_ACL_ERRORS = 0x00000004;

    // Cloud placeholder / OneDrive on-demand attributes
    private const FileAttributes FILE_ATTRIBUTE_RECALL_ON_OPEN = (FileAttributes)0x00040000;
    private const FileAttributes FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS = (FileAttributes)0x00400000;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReplaceFileW(
        string lpReplacedFileName,
        string lpReplacementFileName,
        string? lpBackupFileName,
        uint dwReplaceFlags,
        IntPtr lpExclude,
        IntPtr lpReserved);

    /// <summary>
    /// 使用 Windows 内核 ReplaceFileW 原子替换目标文件，同时保留备份文件直至确认替换成功。
    /// 即使在任意时刻断电或强制终止进程，目标文件或备份文件必然完整存在，不会丢失数据。
    /// </summary>
    public static void AtomicReplace(string targetFilePath, string tempReplacementPath, string backupFilePath)
    {
        uint flags = REPLACEFILE_WRITE_THROUGH | REPLACEFILE_IGNORE_MERGE_ERRORS | REPLACEFILE_IGNORE_ACL_ERRORS;
        bool ok = ReplaceFileW(
            ToExtendedPath(targetFilePath),
            ToExtendedPath(tempReplacementPath),
            ToExtendedPath(backupFilePath),
            flags,
            IntPtr.Zero,
            IntPtr.Zero);

        if (!ok)
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"ReplaceFileW 原子替换失败 (Win32 Error {err})");
        }
    }

    public static string ToExtendedPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            return @"\\?\UNC\" + path.Substring(2);
        return @"\\?\" + Path.GetFullPath(path);
    }

    public static bool IsUnsafeOrCloudPlaceholder(FileAttributes attrs)
    {
        if ((attrs & FileAttributes.ReparsePoint) != 0) return true;
        if ((attrs & FileAttributes.Offline) != 0) return true;
        if ((attrs & FILE_ATTRIBUTE_RECALL_ON_OPEN) != 0) return true;
        if ((attrs & FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS) != 0) return true;
        return false;
    }

    public static bool IsTempOrBackupFile(string filePath)
    {
        return filePath.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith(BackupSuffix, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static bool RestartAsAdministrator()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath)) return false;

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                Verb = "runas"
            };
            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
