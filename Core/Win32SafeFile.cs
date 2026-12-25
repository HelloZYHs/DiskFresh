using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ColdDataRefresher.Core;

public readonly struct FileSafetySnapshot
{
    public uint NumberOfLinks { get; init; }
    public long FileSize { get; init; }
    public long CreationTimeTicks { get; init; }
    public long LastAccessTimeTicks { get; init; }
    public long LastWriteTimeTicks { get; init; }
    public long ChangeTimeTicks { get; init; }
    public FileAttributes Attributes { get; init; }
    public uint VolumeSerialNumber { get; init; }
    public ulong FileIndex { get; init; }
}

public sealed unsafe class AlignedBuffer : IDisposable
{
    private void* _ptr;
    public int Length { get; }
    public uint Alignment { get; }
    public void* Pointer => _ptr;

    public AlignedBuffer(int length, uint alignment)
    {
        if (alignment < 512) alignment = 4096;
        int alignedLen = (int)(((long)length + alignment - 1) / alignment * alignment);
        Length = alignedLen;
        Alignment = alignment;
        _ptr = NativeMemory.AlignedAlloc((nuint)alignedLen, alignment);
    }

    public ReadOnlySpan<byte> AsReadOnlySpan(int count) => new(_ptr, count);

    public void Dispose()
    {
        if (_ptr != null)
        {
            NativeMemory.AlignedFree(_ptr);
            _ptr = null;
        }
        GC.SuppressFinalize(this);
    }

    ~AlignedBuffer()
    {
        if (_ptr != null)
        {
            NativeMemory.AlignedFree(_ptr);
            _ptr = null;
        }
    }
}

public delegate bool ReadChunkCallback(ReadOnlySpan<byte> chunk);

public static class Win32SafeFile
{
    public const string TempSuffix = ".cdrtmp";
    public const string BackupSuffix = ".cdrbak";
    public const string MetaSuffix = ".cdrmeta";

    public static readonly HashSet<string> DefaultExcludedDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "$RECYCLE.BIN",
        "System Volume Information",
        "Windows",
        "Recovery",
        "Config.Msi",
        "$WinREAgent",
        "$SysReset",
        "PerfLogs"
    };

    private const uint REPLACEFILE_WRITE_THROUGH = 0x00000001;
    private const uint REPLACEFILE_IGNORE_MERGE_ERRORS = 0x00000002;
    private const uint REPLACEFILE_IGNORE_ACL_ERRORS = 0x00000004;

    private const int ERROR_INVALID_PARAMETER = 87;
    private const int ERROR_UNABLE_TO_REMOVE_REPLACED = 1175;
    private const int ERROR_UNABLE_TO_MOVE_REPLACEMENT = 1176;
    private const int ERROR_UNABLE_TO_MOVE_REPLACEMENT_2 = 1177;

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_READ_ATTRIBUTES = 0x00000080;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint FILE_SHARE_DELETE = 0x00000004;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_NO_BUFFERING = 0x20000000;
    private const uint FILE_FLAG_SEQUENTIAL_SCAN = 0x08000000;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

    private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
    private const uint ES_CONTINUOUS = 0x80000000;
    private const uint ES_SYSTEM_REQUIRED = 0x00000001;

    // Cloud placeholder / OneDrive on-demand / special NTFS attributes
    private const FileAttributes FILE_ATTRIBUTE_INTEGRITY_STREAM = (FileAttributes)0x00008000;
    private const FileAttributes FILE_ATTRIBUTE_RECALL_ON_OPEN = (FileAttributes)0x00040000;
    private const FileAttributes FILE_ATTRIBUTE_UNPINNED = (FileAttributes)0x00100000;
    private const FileAttributes FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS = (FileAttributes)0x00400000;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
        public long ToTicks() => ((long)dwHighDateTime << 32) | dwLowDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public FILETIME CreationTime;
        public FILETIME LastAccessTime;
        public FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_BASIC_INFO
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STORAGE_PROPERTY_QUERY
    {
        public int PropertyId;
        public int QueryType;
        public uint AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVICE_SEEK_PENALTY_DESCRIPTOR
    {
        public uint Version;
        public uint Size;
        [MarshalAs(UnmanagedType.U1)]
        public bool IncursSeekPenalty;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReplaceFileW(
        string lpReplacedFileName,
        string lpReplacementFileName,
        string? lpBackupFileName,
        uint dwReplaceFlags,
        IntPtr lpExclude,
        IntPtr lpReserved);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe extern bool ReadFile(
        SafeFileHandle hFile,
        void* lpBuffer,
        uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle hFile,
        int fileInformationClass,
        out FILE_BASIC_INFO lpFileInformation,
        uint dwBufferSize);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceW(
        string lpRootPathName,
        out uint lpSectorsPerCluster,
        out uint lpBytesPerSector,
        out uint lpNumberOfFreeClusters,
        out uint lpTotalNumberOfClusters);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref STORAGE_PROPERTY_QUERY lpInBuffer,
        uint nInBufferSize,
        out DEVICE_SEEK_PENALTY_DESCRIPTOR lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint esFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushFileBuffers(SafeFileHandle hFile);

    /// <summary>
    /// 对已完成替换和时间戳更新的目标文件执行一次 FlushFileBuffers，确保新元数据与目录项刷入物理介质后再删除 .cdrbak。
    /// </summary>
    public static bool TryFlushFileToDisk(string filePath)
    {
        try
        {
            using var handle = CreateFileW(
                ToExtendedPath(filePath),
                GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (handle.IsInvalid) return false;
            return FlushFileBuffers(handle);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 使用 Windows 内核 ReplaceFileW 原子替换目标文件，同时保留备份文件直至确认替换成功。
    /// 默认严格保留 ACL 与元数据（不静默忽略 ACL/合并错误）；仅在显式允许或非 NTFS 卷上才传入忽略标记。
    /// 特别处理 Win32 Error 1177（原文件已被移到备份但回滚失败）的极端应急恢复。
    /// </summary>
    public static void AtomicReplace(
        string targetFilePath,
        string tempReplacementPath,
        string backupFilePath,
        bool ignoreAclAndMergeErrors = false)
    {
        uint flags = REPLACEFILE_WRITE_THROUGH;
        if (ignoreAclAndMergeErrors)
            flags |= REPLACEFILE_IGNORE_MERGE_ERRORS | REPLACEFILE_IGNORE_ACL_ERRORS;

        string extTarget = ToExtendedPath(targetFilePath);
        string extTemp = ToExtendedPath(tempReplacementPath);
        string extBackup = ToExtendedPath(backupFilePath);

        bool ok = ReplaceFileW(extTarget, extTemp, extBackup, flags, IntPtr.Zero, IntPtr.Zero);
        if (!ok)
        {
            int err = Marshal.GetLastWin32Error();

            // Win32 Error 1177: 原文件已重命名为 backupFilePath，但替换与内核自动回滚均失败，必须立刻尝试手动恢复备份！
            if (err == ERROR_UNABLE_TO_MOVE_REPLACEMENT_2)
            {
                bool recovered = false;
                try
                {
                    if (!File.Exists(extTarget) && File.Exists(extBackup))
                    {
                        File.Move(extBackup, extTarget);
                        recovered = true;
                    }
                }
                catch { }

                string extra = recovered
                    ? "已自动从备份恢复原文件"
                    : $"请立即通过“恢复/清理”或手动将备份文件 {backupFilePath} 还原为原文件！";
                throw new Win32Exception(err, $"ReplaceFileW 严重异常 (Win32 Error 1177)，{extra}");
            }

            string hint = err switch
            {
                ERROR_UNABLE_TO_REMOVE_REPLACED => "无法移除原文件（可能被占用或只读），原文件完好无损",
                ERROR_UNABLE_TO_MOVE_REPLACEMENT => "无法将新副本移入目标位置，原文件已由内核保持完好",
                5 => "拒绝访问（可能是 ACL 权限合并受限，可尝试以管理员身份运行或允许忽略 ACL 合并错误）",
                _ => "原文件未受损"
            };
            throw new Win32Exception(err, $"ReplaceFileW 原子替换失败 (Win32 Error {err}: {hint})");
        }
    }

    /// <summary>
    /// 通过已打开的文件句柄读取硬链接数、ChangeTime（元数据变更时间）、精确文件大小与 FileIndex。
    /// </summary>
    public static bool TryGetFileSafetySnapshot(SafeFileHandle handle, out FileSafetySnapshot snapshot)
    {
        snapshot = default;
        if (handle.IsInvalid || handle.IsClosed) return false;
        if (!GetFileInformationByHandle(handle, out var info)) return false;

        long creationTicks = info.CreationTime.ToTicks();
        long lastAccessTicks = info.LastAccessTime.ToTicks();
        long lastWriteTicks = info.LastWriteTime.ToTicks();
        long changeTicks = lastWriteTicks;

        if (GetFileInformationByHandleEx(handle, 0 /* FileBasicInfo */, out var basic, (uint)Marshal.SizeOf<FILE_BASIC_INFO>()))
        {
            creationTicks = basic.CreationTime;
            lastAccessTicks = basic.LastAccessTime;
            lastWriteTicks = basic.LastWriteTime;
            changeTicks = basic.ChangeTime;
        }

        snapshot = new FileSafetySnapshot
        {
            NumberOfLinks = info.NumberOfLinks,
            FileSize = ((long)info.FileSizeHigh << 32) | info.FileSizeLow,
            CreationTimeTicks = creationTicks,
            LastAccessTimeTicks = lastAccessTicks,
            LastWriteTimeTicks = lastWriteTicks,
            ChangeTimeTicks = changeTicks,
            Attributes = (FileAttributes)info.FileAttributes,
            VolumeSerialNumber = info.VolumeSerialNumber,
            FileIndex = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow
        };
        return true;
    }

    /// <summary>
    /// 以最小权限（仅 FILE_READ_ATTRIBUTES）读取文件安全快照，不阻塞读写也不修改访问时间。
    /// </summary>
    public static bool TryGetFileSafetySnapshot(string filePath, out FileSafetySnapshot snapshot)
    {
        snapshot = default;
        using var handle = CreateFileW(
            ToExtendedPath(filePath),
            FILE_READ_ATTRIBUTES,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS,
            IntPtr.Zero);

        if (handle.IsInvalid) return false;
        return TryGetFileSafetySnapshot(handle, out snapshot);
    }

    /// <summary>
    /// 获取目标路径所在卷的扇区对齐大小（至少 4096 字节，适配 4Kn / NVMe SSD）。
    /// </summary>
    public static uint GetSectorAlignment(string filePath)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(filePath));
            if (!string.IsNullOrEmpty(root) &&
                GetDiskFreeSpaceW(root, out _, out uint bytesPerSector, out _, out _) &&
                bytesPerSector >= 512 &&
                bytesPerSector <= 65536)
            {
                return Math.Max(4096u, bytesPerSector);
            }
        }
        catch { }
        return 4096u;
    }

    /// <summary>
    /// 使用 FILE_FLAG_NO_BUFFERING 绕过 Windows 系统页缓存直读物理介质（用于真实回读校验和防缓存虚高测速）。
    /// 若底层卷/驱动不支持无缓冲读取，自动安全回退到普通流读取并通过 usedNoBuffering=false 告知调用方。
    /// </summary>
    public static unsafe long ReadDirectFromDisk(
        string filePath,
        int chunkSize,
        ReadChunkCallback onChunk,
        bool preferNoBuffering,
        out bool usedNoBuffering,
        CancellationToken ct)
    {
        usedNoBuffering = false;
        string extPath = ToExtendedPath(filePath);

        if (preferNoBuffering)
        {
            uint alignment = GetSectorAlignment(filePath);
            using var handle = CreateFileW(
                extPath,
                GENERIC_READ,
                FILE_SHARE_READ,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_NO_BUFFERING | FILE_FLAG_SEQUENTIAL_SCAN,
                IntPtr.Zero);

            if (!handle.IsInvalid)
            {
                using var alignedBuf = new AlignedBuffer(chunkSize, alignment);
                long totalRead = 0;
                bool firstChunk = true;
                bool fallbackNeeded = false;

                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    bool ok = ReadFile(handle, alignedBuf.Pointer, (uint)alignedBuf.Length, out uint bytesRead, IntPtr.Zero);
                    if (!ok)
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (firstChunk && err == ERROR_INVALID_PARAMETER)
                        {
                            fallbackNeeded = true;
                            break;
                        }
                        throw new Win32Exception(err, $"无缓冲直读失败 (Win32 Error {err})");
                    }

                    firstChunk = false;
                    if (bytesRead == 0) break;

                    totalRead += bytesRead;
                    bool keepGoing = onChunk(alignedBuf.AsReadOnlySpan((int)bytesRead));
                    if (!keepGoing) break;
                }

                if (!fallbackNeeded)
                {
                    usedNoBuffering = true;
                    return totalRead;
                }
            }
        }

        // 回退到常规顺序流读取
        using var fs = new FileStream(extPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
        byte[] buf = System.Buffers.ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            long totalRead = 0;
            int n;
            while ((n = fs.Read(buf, 0, Math.Min(chunkSize, buf.Length))) > 0)
            {
                ct.ThrowIfCancellationRequested();
                totalRead += n;
                if (!onChunk(buf.AsSpan(0, n))) break;
            }
            return totalRead;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buf);
        }
    }

    /// <summary>
    /// 双缓冲 Ping-Pong 流水线物理直读（FILE_FLAG_NO_BUFFERING）：
    /// 磁盘读取块 N+1 到缓冲 B 的同时，后台单线程顺序消费缓冲 A（如计算 SHA-256），
    /// 严格保序、零数据竞争，并在 finally 中强制等待后台任务完全退出后再释放非托管对齐内存。
    /// </summary>
    public static unsafe long ReadDirectFromDiskPipelined(
        string filePath,
        int chunkSize,
        Action<nint, int> onUnmanagedChunk,
        Action<byte[], int> onManagedFallbackChunk,
        bool preferNoBuffering,
        out bool usedNoBuffering,
        CancellationToken ct,
        Action? beforeNextRead = null)
    {
        usedNoBuffering = false;
        string extPath = ToExtendedPath(filePath);

        if (preferNoBuffering)
        {
            uint alignment = GetSectorAlignment(filePath);
            using var handle = CreateFileW(
                extPath,
                GENERIC_READ,
                FILE_SHARE_READ,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_NO_BUFFERING | FILE_FLAG_SEQUENTIAL_SCAN,
                IntPtr.Zero);

            if (!handle.IsInvalid)
            {
                AlignedBuffer? bufA = null;
                AlignedBuffer? bufB = null;
                Task? pendingTask = null;

                try
                {
                    bufA = new AlignedBuffer(chunkSize, alignment);
                    bufB = new AlignedBuffer(chunkSize, alignment);

                    AlignedBuffer active = bufA;
                    AlignedBuffer standby = bufB;

                    long totalRead = 0;
                    bool firstChunk = true;
                    bool fallbackNeeded = false;

                    while (true)
                    {
                        beforeNextRead?.Invoke();
                        ct.ThrowIfCancellationRequested();
                        bool ok = ReadFile(handle, active.Pointer, (uint)active.Length, out uint bytesRead, IntPtr.Zero);
                        if (!ok)
                        {
                            int err = Marshal.GetLastWin32Error();
                            if (firstChunk && err == ERROR_INVALID_PARAMETER)
                            {
                                fallbackNeeded = true;
                                break;
                            }
                            throw new Win32Exception(err, $"无缓冲直读失败 (Win32 Error {err})");
                        }

                        firstChunk = false;
                        if (bytesRead == 0) break;

                        totalRead += bytesRead;

                        // 等待上一块消费完毕，确保严格保序且 standby 缓冲可安全复用
                        if (pendingTask is not null)
                        {
                            pendingTask.GetAwaiter().GetResult();
                            pendingTask = null;
                        }

                        nint ptrToProcess = (nint)active.Pointer;
                        int lenToProcess = (int)bytesRead;
                        pendingTask = Task.Run(() => onUnmanagedChunk(ptrToProcess, lenToProcess));

                        // 交换双缓冲：下一轮 ReadFile 写入另一块独立内存，与后台只读消费完全隔离
                        (active, standby) = (standby, active);
                    }

                    // 合流等待最后一块消费完成（并传播任何异常）
                    if (pendingTask is not null)
                    {
                        pendingTask.GetAwaiter().GetResult();
                        pendingTask = null;
                    }

                    if (!fallbackNeeded)
                    {
                        usedNoBuffering = true;
                        return totalRead;
                    }
                }
                finally
                {
                    // 安全铁律：无论正常/异常/取消，必须先等后台任务 100% 退出，再释放非托管对齐内存！
                    if (pendingTask is not null)
                    {
                        try { pendingTask.GetAwaiter().GetResult(); } catch { }
                    }
                    bufA?.Dispose();
                    bufB?.Dispose();
                }
            }
        }

        // 回退到双缓冲普通顺序流读取
        using var fs = new FileStream(extPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
        byte[]? mBufA = null;
        byte[]? mBufB = null;
        Task? mPendingTask = null;
        try
        {
            mBufA = System.Buffers.ArrayPool<byte>.Shared.Rent(chunkSize);
            mBufB = System.Buffers.ArrayPool<byte>.Shared.Rent(chunkSize);
            byte[] active = mBufA;
            byte[] standby = mBufB;
            int readLen = Math.Min(chunkSize, Math.Min(mBufA.Length, mBufB.Length));
            long totalRead = 0;

            int n;
            while (true)
            {
                beforeNextRead?.Invoke();
                ct.ThrowIfCancellationRequested();
                n = fs.Read(active, 0, readLen);
                if (n <= 0) break;
                totalRead += n;

                if (mPendingTask is not null)
                {
                    mPendingTask.GetAwaiter().GetResult();
                    mPendingTask = null;
                }

                byte[] bufToProcess = active;
                int lenToProcess = n;
                mPendingTask = Task.Run(() => onManagedFallbackChunk(bufToProcess, lenToProcess));

                (active, standby) = (standby, active);
            }

            if (mPendingTask is not null)
            {
                mPendingTask.GetAwaiter().GetResult();
                mPendingTask = null;
            }

            return totalRead;
        }
        finally
        {
            if (mPendingTask is not null)
            {
                try { mPendingTask.GetAwaiter().GetResult(); } catch { }
            }
            if (mBufA is not null) System.Buffers.ArrayPool<byte>.Shared.Return(mBufA);
            if (mBufB is not null) System.Buffers.ArrayPool<byte>.Shared.Return(mBufB);
        }
    }

    /// <summary>
    /// 绕过系统页缓存（FILE_FLAG_NO_BUFFERING）物理直读文件并计算完整 SHA-256 哈希，用于崩溃恢复阶段的逐字节完整性核验。
    /// </summary>
    public static string ComputeSha256Direct(string filePath, CancellationToken ct, out long bytesRead, out bool usedNoBuffering)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        bytesRead = ReadDirectFromDisk(
            filePath,
            4 * 1024 * 1024,
            chunk =>
            {
                sha.AppendData(chunk);
                return true;
            },
            preferNoBuffering: true,
            out usedNoBuffering,
            ct);
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    /// <summary>
    /// 检测目标路径所在卷的介质类型（SSD/HDD/网络）和文件系统（NTFS/exFAT/FAT32）。
    /// </summary>
    public static VolumeSafetyInfo InspectVolume(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            return new VolumeSafetyInfo { SummaryText = "未选择目录" };

        string fullPath;
        try { fullPath = Path.GetFullPath(directoryPath); }
        catch { return new VolumeSafetyInfo { SummaryText = "无效路径" }; }

        bool isUnc = fullPath.StartsWith(@"\\", StringComparison.Ordinal);
        string root = Path.GetPathRoot(fullPath) ?? string.Empty;

        if (isUnc)
        {
            return new VolumeSafetyInfo
            {
                RootPath = root,
                IsNetworkPath = true,
                DriveType = DriveType.Network,
                FileSystem = "网络共享(SMB/UNC)",
                IsNtfs = false,
                IsSsd = null,
                SummaryText = "网络路径（不建议刷新）",
                HasSafetyWarning = true,
                WarningMessage = "目标位于网络共享路径（UNC/SMB），冷数据刷新仅适用于本地 SSD，在网络盘执行会产生巨大网络流量且无法保证原子替换语义。"
            };
        }

        DriveType driveType = DriveType.Unknown;
        string fsName = "未知";
        try
        {
            var di = new DriveInfo(root);
            driveType = di.DriveType;
            fsName = di.DriveFormat;
        }
        catch { }

        bool isNtfs = string.Equals(fsName, "NTFS", StringComparison.OrdinalIgnoreCase);
        bool? isSsd = TryQueryIsSsd(root);

        var warnings = new List<string>();
        if (driveType == DriveType.Network)
            warnings.Add("目标驱动器为网络映射盘，不适合执行 SSD 冷数据刷新。");
        if (isSsd == false)
            warnings.Add("检测到目标卷具有机械寻道延迟（疑似机械硬盘 HDD），HDD 不存在 NAND 电荷泄漏问题，刷新只会增加磁盘碎片和磨损。");
        if (!isNtfs)
            warnings.Add($"目标文件系统为 {fsName}（非 NTFS），不支持完整的 NTFS ACL/元数据原子合并语义，且 FAT32 存在 4 GB 单文件上限。");

        string mediaLabel = isSsd switch
        {
            true => "SSD",
            false => "HDD(非SSD)",
            null => driveType == DriveType.Removable ? "可移动盘" : "未知介质"
        };

        return new VolumeSafetyInfo
        {
            RootPath = root,
            IsNetworkPath = driveType == DriveType.Network,
            DriveType = driveType,
            FileSystem = fsName,
            IsNtfs = isNtfs,
            IsSsd = isSsd,
            SummaryText = $"{fsName} · {mediaLabel}",
            HasSafetyWarning = warnings.Count > 0,
            WarningMessage = string.Join(Environment.NewLine + "• ", warnings.Prepend("检测到以下存储环境风险："))
        };
    }

    private static bool? TryQueryIsSsd(string driveRoot)
    {
        if (string.IsNullOrEmpty(driveRoot) || driveRoot.Length < 2 || driveRoot[1] != ':')
            return null;

        string volumePath = @"\\.\" + driveRoot.Substring(0, 2);
        using var handle = CreateFileW(
            volumePath,
            0, // 查询存储属性无需管理员写权限
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid) return null;

        var query = new STORAGE_PROPERTY_QUERY
        {
            PropertyId = 7, // StorageDeviceSeekPenaltyProperty
            QueryType = 0,  // PropertyStandardQuery
            AdditionalParameters = 0
        };

        bool ok = DeviceIoControl(
            handle,
            IOCTL_STORAGE_QUERY_PROPERTY,
            ref query,
            (uint)Marshal.SizeOf<STORAGE_PROPERTY_QUERY>(),
            out var desc,
            (uint)Marshal.SizeOf<DEVICE_SEEK_PENALTY_DESCRIPTOR>(),
            out uint bytesReturned,
            IntPtr.Zero);

        if (!ok || bytesReturned < 9) return null;
        return !desc.IncursSeekPenalty;
    }

    /// <summary>
    /// 阻止系统在长时间刷新期间自动休眠/睡眠（Dispose 时自动恢复）。
    /// </summary>
    public static IDisposable PreventSystemSleep() => new SleepInhibitor();

    private sealed class SleepInhibitor : IDisposable
    {
        private bool _disposed;

        public SleepInhibitor()
        {
            try { SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED); } catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { SetThreadExecutionState(ES_CONTINUOUS); } catch { }
        }
    }

    /// <summary>
    /// 按卷获取命名互斥锁，防止同一台电脑同时启动多个实例操作同一磁盘卷导致临时文件/备份被互相误删。
    /// </summary>
    public static IDisposable AcquireVolumeLock(string targetDirectory)
    {
        string full = Path.GetFullPath(targetDirectory);
        string root = (Path.GetPathRoot(full) ?? full).ToUpperInvariant();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root)))[..16];
        string mutexName = $@"Local\ColdDataRefresher_VolLock_{hash}";

        var mutex = new Mutex(initiallyOwned: false, mutexName);
        bool acquired;
        try
        {
            acquired = mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            // 前一个实例异常崩溃释放了锁，当前实例安全接管
            acquired = true;
        }

        if (!acquired)
        {
            mutex.Dispose();
            throw new InvalidOperationException($"检测到另一个 ColdDataRefresher 实例正在操作同一磁盘卷 ({root})。为防止并发清理或覆盖临时/备份文件，已阻止本次操作。");
        }

        return new MutexReleaser(mutex);
    }

    private sealed class MutexReleaser(Mutex mutex) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { mutex.ReleaseMutex(); } catch { }
            mutex.Dispose();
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

    /// <summary>
    /// 检查文件属性是否属于不安全/特殊类型；安全则返回 null，否则返回跳过原因。
    /// </summary>
    public static string? GetUnsafeFileReason(FileAttributes attrs, bool skipCompressed = true)
    {
        if ((attrs & FileAttributes.ReparsePoint) != 0) return "符号链接/重解析点";
        if ((attrs & FileAttributes.Offline) != 0 ||
            (attrs & FILE_ATTRIBUTE_RECALL_ON_OPEN) != 0 ||
            (attrs & FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS) != 0 ||
            (attrs & FILE_ATTRIBUTE_UNPINNED) != 0)
            return "云端按需占位文件";
        if ((attrs & FileAttributes.Encrypted) != 0) return "EFS 加密文件（防止明文落盘）";
        if ((attrs & FileAttributes.SparseFile) != 0) return "稀疏文件（防止空洞写实撑爆空间）";
        if ((attrs & FileAttributes.Device) != 0) return "设备节点文件";
        if ((attrs & FILE_ATTRIBUTE_INTEGRITY_STREAM) != 0) return "ReFS 完整性流文件";
        if (skipCompressed && (attrs & FileAttributes.Compressed) != 0) return "NTFS 压缩文件（防止体积膨胀）";
        return null;
    }

    public static bool IsUnsafeOrCloudPlaceholder(FileAttributes attrs, bool skipCompressed = true)
        => GetUnsafeFileReason(attrs, skipCompressed) is not null;

    public static bool IsTempOrBackupFile(string filePath)
    {
        return filePath.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith(BackupSuffix, StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith(MetaSuffix, StringComparison.OrdinalIgnoreCase);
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
