using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

namespace ColdDataRefresher.Core;

public sealed class ColdDataEngine
{
    private const int BufferSize = 4 * 1024 * 1024; // 4 MB 大缓冲，兼顾顺序吞吐与内存占用

    private static readonly HashSet<string> DefaultExcludedDirNames = new(StringComparer.OrdinalIgnoreCase)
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

    private readonly ProgressStore _progressStore;

    public ColdDataEngine(ProgressStore progressStore)
    {
        _progressStore = progressStore;
    }

    /// <summary>
    /// 扫描目标目录，筛选出符合时间、大小与安全条件的冷数据文件列表。
    /// </summary>
    public Task<List<ColdFileItem>> ScanAsync(
        RefreshOptions options,
        Action<int, long, string>? onScanProgress = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var results = new List<ColdFileItem>();
            string root = Path.GetFullPath(options.TargetDirectory);
            if (!Directory.Exists(root))
                throw new DirectoryNotFoundException($"目标目录不存在: {root}");

            long minBytes = (long)Math.Max(0, options.MinFileSizeMB * 1024.0 * 1024.0);
            DateTime? cutoffLocal = options.TimeFilterMode switch
            {
                TimeFilterMode.OlderThanDays when options.ColdDays > 0 => DateTime.Now.AddDays(-options.ColdDays),
                TimeFilterMode.BeforeSpecificDate => options.CutoffLocalTime,
                _ => null
            };

            var stack = new Stack<string>();
            stack.Push(root);

            int scannedCount = 0;
            long matchedBytes = 0;
            var sw = Stopwatch.StartNew();

            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                string currentDir = stack.Pop();

                string[] files;
                try
                {
                    files = Directory.GetFiles(currentDir);
                }
                catch (Exception ex)
                {
                    log?.Invoke($"[跳过无权限目录] {currentDir} ({ex.Message})");
                    continue;
                }

                foreach (string filePath in files)
                {
                    ct.ThrowIfCancellationRequested();
                    scannedCount++;

                    if (Win32SafeFile.IsTempOrBackupFile(filePath))
                        continue;

                    FileInfo fi;
                    FileAttributes attrs;
                    try
                    {
                        fi = new FileInfo(filePath);
                        attrs = fi.Attributes;
                    }
                    catch
                    {
                        continue;
                    }

                    if (Win32SafeFile.IsUnsafeOrCloudPlaceholder(attrs))
                        continue;

                    if (options.SkipSystemAndHidden &&
                        ((attrs & FileAttributes.System) != 0 || (attrs & FileAttributes.Hidden) != 0))
                        continue;

                    if (options.SkipReadOnly && (attrs & FileAttributes.ReadOnly) != 0)
                        continue;

                    long size = fi.Length;
                    if (size <= 0 || size < minBytes)
                        continue;

                    DateTime targetTimeLocal = options.FilterTimeField == TimeFieldType.LastWriteTime
                        ? fi.LastWriteTime
                        : fi.CreationTime;

                    if (cutoffLocal.HasValue && targetTimeLocal >= cutoffLocal.Value)
                        continue;

                    bool alreadyDone = options.SkipAlreadyRefreshed &&
                                       _progressStore.IsAlreadyRefreshed(filePath, size, fi.LastWriteTimeUtc);

                    string rel = Path.GetRelativePath(root, filePath);
                    var item = new ColdFileItem
                    {
                        FullPath = filePath,
                        RelativePath = rel,
                        SizeBytes = size,
                        OriginalLastWriteUtc = fi.LastWriteTimeUtc,
                        OriginalCreationUtc = fi.CreationTimeUtc,
                        DisplayTime = targetTimeLocal,
                        IsSelected = !alreadyDone,
                        Status = alreadyDone ? FileRefreshStatus.SkippedAlreadyDone : FileRefreshStatus.Pending,
                        Message = alreadyDone ? "近期已刷新（断点记录跳过）" : "待刷新"
                    };

                    results.Add(item);
                    if (!alreadyDone) matchedBytes += size;

                    if (sw.ElapsedMilliseconds >= 150)
                    {
                        onScanProgress?.Invoke(scannedCount, matchedBytes, currentDir);
                        sw.Restart();
                    }
                }

                try
                {
                    foreach (string subDir in Directory.GetDirectories(currentDir))
                    {
                        ct.ThrowIfCancellationRequested();
                        string dirName = Path.GetFileName(subDir);
                        if (options.ExcludeCommonSystemDirs && DefaultExcludedDirNames.Contains(dirName))
                            continue;

                        try
                        {
                            var dirAttrs = File.GetAttributes(subDir);
                            if ((dirAttrs & FileAttributes.ReparsePoint) != 0)
                                continue;
                            stack.Push(subDir);
                        }
                        catch
                        {
                            // 跳过无权限子目录
                        }
                    }
                }
                catch { }
            }

            onScanProgress?.Invoke(scannedCount, matchedBytes, "扫描完成");
            return results;
        }, ct);
    }

    /// <summary>
    /// 执行冷数据刷新：先自动清理/恢复残留临时文件，再按并发度执行安全原子刷新。
    /// </summary>
    public async Task RefreshAsync(
        IList<ColdFileItem> items,
        RefreshOptions options,
        ManualResetEventSlim pauseEvent,
        Action<ProgressSnapshot>? onProgress = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        // 启动前先执行一次残留恢复与清理，确保异常中断后的 .cdrbak / .cdrtmp 得到妥善处理
        var recovery = RecoveryManager.RecoverAndClean(options.TargetDirectory, log, ct);
        if (recovery.RestoredBackups > 0 || recovery.DeletedTempFiles > 0 || recovery.DeletedBackupFiles > 0)
        {
            log?.Invoke($"[启动自检] 恢复备份 {recovery.RestoredBackups} 个，清理临时文件 {recovery.DeletedTempFiles} 个，清理旧备份 {recovery.DeletedBackupFiles} 个。");
        }

        var targets = items.Where(x => x.IsSelected && x.Status == FileRefreshStatus.Pending).ToList();
        int totalFiles = targets.Count;
        long totalBytes = targets.Sum(x => x.SizeBytes);

        int processedFiles = 0;
        int completedFiles = 0;
        int skippedFiles = 0;
        int failedFiles = 0;
        long processedBytes = 0;

        var totalSw = Stopwatch.StartNew();
        int concurrency = Math.Clamp(options.MaxConcurrency, 1, 4);
        using var semaphore = new SemaphoreSlim(concurrency, concurrency);

        string currentFileName = string.Empty;
        double currentFilePercent = 0;
        double instantSpeedMBps = 0;
        var reportGate = new object();
        var lastReportSw = Stopwatch.StartNew();

        void EmitProgress(bool force = false)
        {
            lock (reportGate)
            {
                if (!force && lastReportSw.ElapsedMilliseconds < 120) return;
                lastReportSw.Restart();

                long doneBytes = Interlocked.Read(ref processedBytes);
                TimeSpan elapsed = totalSw.Elapsed;
                TimeSpan? eta = null;
                if (doneBytes > 0 && totalBytes > doneBytes && elapsed.TotalSeconds > 0.5)
                {
                    double bytesPerSec = doneBytes / elapsed.TotalSeconds;
                    if (bytesPerSec > 0)
                        eta = TimeSpan.FromSeconds((totalBytes - doneBytes) / bytesPerSec);
                }

                onProgress?.Invoke(new ProgressSnapshot
                {
                    TotalFiles = totalFiles,
                    ProcessedFiles = Volatile.Read(ref processedFiles),
                    CompletedFiles = Volatile.Read(ref completedFiles),
                    SkippedFiles = Volatile.Read(ref skippedFiles),
                    FailedFiles = Volatile.Read(ref failedFiles),
                    TotalBytes = totalBytes,
                    ProcessedBytes = doneBytes,
                    CurrentFilePercent = currentFilePercent,
                    CurrentFileName = currentFileName,
                    InstantSpeedMBps = instantSpeedMBps,
                    Elapsed = elapsed,
                    EstimatedRemaining = eta
                });
            }
        }

        EmitProgress(force: true);

        var tasks = new List<Task>(targets.Count);
        foreach (var item in targets)
        {
            ct.ThrowIfCancellationRequested();
            pauseEvent.Wait(ct);

            await semaphore.WaitAsync(ct).ConfigureAwait(false);

            tasks.Add(Task.Run(() =>
            {
                try
                {
                    pauseEvent.Wait(ct);
                    ct.ThrowIfCancellationRequested();

                    long fileReportedBytes = 0;
                    var result = RefreshSingleFile(
                        item,
                        options,
                        pauseEvent,
                        (bytesDelta, filePct, speedMBps) =>
                        {
                            if (bytesDelta > 0)
                            {
                                long remainingForFile = item.SizeBytes - fileReportedBytes;
                                long add = Math.Min(bytesDelta, Math.Max(0, remainingForFile));
                                if (add > 0)
                                {
                                    fileReportedBytes += add;
                                    Interlocked.Add(ref processedBytes, add);
                                }
                            }
                            currentFileName = item.RelativePath;
                            currentFilePercent = filePct;
                            instantSpeedMBps = speedMBps;
                            EmitProgress();
                        },
                        log,
                        ct);

                    // 补齐当前文件的总字节进度
                    long left = item.SizeBytes - fileReportedBytes;
                    if (left > 0) Interlocked.Add(ref processedBytes, left);

                    Interlocked.Increment(ref processedFiles);
                    if (result == FileRefreshStatus.Completed)
                        Interlocked.Increment(ref completedFiles);
                    else if (result == FileRefreshStatus.Failed)
                        Interlocked.Increment(ref failedFiles);
                    else
                        Interlocked.Increment(ref skippedFiles);

                    EmitProgress(force: true);
                }
                catch (OperationCanceledException)
                {
                    // 取消时保持状态为待刷新，不计入失败
                }
                finally
                {
                    semaphore.Release();
                }
            }, ct));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        EmitProgress(force: true);
    }

    /// <summary>
    /// 单个文件的防丢数据安全刷新：
    /// 1. 预检查（存在/云占位/空间/占用）
    /// 2. 可选只读测速探针（快速文件零写入直接跳过）
    /// 3. 流式复制到同目录隐藏临时文件 .cdrtmp 并计算源哈希
    /// 4. FlushToDisk 强制落盘 + 回读 .cdrtmp 完整校验哈希一致
    /// 5. 二次核对源文件未在刷新期间被外部修改
    /// 6. Win32 ReplaceFileW 原子替换（自动生成 .cdrbak 备份），替换成功后再应用目标时间戳并删除 .cdrbak
    /// </summary>
    public FileRefreshStatus RefreshSingleFile(
        ColdFileItem item,
        RefreshOptions options,
        ManualResetEventSlim pauseEvent,
        Action<long, double, double>? onBytesProgress,
        Action<string>? log,
        CancellationToken ct)
    {
        string targetPath = item.FullPath;
        string? tempPath = null;
        string? backupPath = null;
        bool clearedReadOnly = false;
        FileAttributes origAttrs = FileAttributes.Normal;

        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            if (!File.Exists(targetPath))
            {
                item.Status = FileRefreshStatus.SkippedLockedOrSystem;
                item.Message = "文件已不存在";
                return item.Status;
            }

            var fi = new FileInfo(targetPath);
            origAttrs = fi.Attributes;

            if (Win32SafeFile.IsUnsafeOrCloudPlaceholder(origAttrs))
            {
                item.Status = FileRefreshStatus.SkippedLockedOrSystem;
                item.Message = "符号链接或云端占位文件，已安全跳过";
                return item.Status;
            }

            long origLength = fi.Length;
            DateTime origCreationUtc = fi.CreationTimeUtc;
            DateTime origLastWriteUtc = fi.LastWriteTimeUtc;
            DateTime origLastAccessUtc = fi.LastAccessTimeUtc;

            // 检查可用磁盘空间（确保写入临时文件不会撑爆磁盘）
            string? root = Path.GetPathRoot(targetPath);
            if (!string.IsNullOrEmpty(root))
            {
                var drive = new DriveInfo(root);
                long required = origLength + options.MinFreeSpaceMarginBytes;
                if (drive.AvailableFreeSpace < required)
                {
                    item.Status = FileRefreshStatus.SkippedNoSpace;
                    item.Message = $"磁盘空间不足（需要 {ColdFileItem.FormatBytes(required)}，剩余 {ColdFileItem.FormatBytes(drive.AvailableFreeSpace)}）";
                    log?.Invoke($"[空间不足跳过] {targetPath}: {item.Message}");
                    return item.Status;
                }
            }

            // 以只读 + 允许其他进程只读的方式打开源文件（若被其他程序独占写，会立刻安全跳过）
            FileStream srcStream;
            try
            {
                srcStream = new FileStream(
                    targetPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 4096,
                    FileOptions.SequentialScan);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                item.Status = FileRefreshStatus.SkippedLockedOrSystem;
                item.Message = $"文件被占用或无权访问: {ex.Message}";
                log?.Invoke($"[占用跳过] {targetPath}: {ex.Message}");
                return item.Status;
            }

            string sourceHash;
            using (srcStream)
            {
                using var sha256 = options.HashAlgorithm == HashAlgorithmType.Sha256
                    ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
                    : null;
                var crc32 = options.HashAlgorithm == HashAlgorithmType.Crc32 ? new FastCrc32() : null;

                // 可选：智能测速探针（先只读采样，速度达标则完全不写入 SSD！）
                byte[]? probeCache = null;
                int probeCacheLen = 0;

                if (options.EnableSpeedProbe)
                {
                    item.Status = FileRefreshStatus.Probing;
                    item.Message = "正在测速...";

                    int probeTarget = (int)Math.Min(origLength, (long)Math.Clamp(options.ProbeSampleMB, 1, 64) * 1024 * 1024);
                    probeCache = ArrayPool<byte>.Shared.Rent(probeTarget);
                    try
                    {
                        var probeSw = Stopwatch.StartNew();
                        int totalProbeRead = 0;
                        while (totalProbeRead < probeTarget)
                        {
                            pauseEvent.Wait(ct);
                            ct.ThrowIfCancellationRequested();
                            int chunk = Math.Min(BufferSize, probeTarget - totalProbeRead);
                            int n = srcStream.Read(probeCache, totalProbeRead, chunk);
                            if (n == 0) break;
                            totalProbeRead += n;
                        }
                        probeSw.Stop();
                        probeCacheLen = totalProbeRead;

                        double sec = Math.Max(probeSw.Elapsed.TotalSeconds, 0.001);
                        double probeMBps = (totalProbeRead / (1024.0 * 1024.0)) / sec;
                        item.ReadSpeedMBps = probeMBps;

                        // 读取速度高于设定阈值，说明不是冷数据掉速文件，直接跳过！
                        if (totalProbeRead >= 1024 * 1024 && probeMBps >= options.SpeedThresholdMBps)
                        {
                            item.Status = FileRefreshStatus.SkippedFast;
                            item.Message = $"读取速度 {probeMBps:F0} MB/s >= {options.SpeedThresholdMBps:F0} MB/s，无需刷新";
                            log?.Invoke($"[测速达标跳过] {item.RelativePath} ({probeMBps:F0} MB/s)");
                            return item.Status;
                        }
                    }
                    catch
                    {
                        ArrayPool<byte>.Shared.Return(probeCache);
                        throw;
                    }
                }

                // 阶段 1：写入同目录隐藏临时文件 .cdrtmp
                string token = Guid.NewGuid().ToString("N");
                tempPath = RecoveryManager.BuildSiblingTempPath(targetPath, token, Win32SafeFile.TempSuffix);
                backupPath = RecoveryManager.BuildSiblingTempPath(targetPath, token, Win32SafeFile.BackupSuffix);

                item.Status = FileRefreshStatus.Refreshing;
                item.Message = "正在写入新副本...";

                var copySw = Stopwatch.StartNew();
                long totalCopied = 0;

                using (var dstStream = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 4096,
                    FileOptions.SequentialScan))
                {
                    // 设置临时文件隐藏属性，减少对用户目录视野干扰
                    try { File.SetAttributes(tempPath, FileAttributes.Hidden | FileAttributes.Temporary); } catch { }

                    // 预分配连续空间，降低 NTFS 碎片并提升顺序写性能
                    if (origLength > 0)
                        dstStream.SetLength(origLength);

                    if (probeCache is not null)
                    {
                        try
                        {
                            if (probeCacheLen > 0)
                            {
                                dstStream.Write(probeCache, 0, probeCacheLen);
                                UpdateHash(sha256, crc32, probeCache.AsSpan(0, probeCacheLen));
                                totalCopied += probeCacheLen;
                                onBytesProgress?.Invoke(probeCacheLen, origLength > 0 ? totalCopied * 100.0 / origLength : 100.0, item.ReadSpeedMBps);
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(probeCache);
                            probeCache = null;
                        }
                    }

                    int read;
                    while ((read = srcStream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        pauseEvent.Wait(ct);
                        ct.ThrowIfCancellationRequested();

                        dstStream.Write(buffer, 0, read);
                        UpdateHash(sha256, crc32, buffer.AsSpan(0, read));
                        totalCopied += read;

                        double sec = Math.Max(copySw.Elapsed.TotalSeconds, 0.001);
                        double speed = (totalCopied / (1024.0 * 1024.0)) / sec;
                        onBytesProgress?.Invoke(read, origLength > 0 ? totalCopied * 100.0 / origLength : 100.0, speed);
                    }

                    // 强制刷入物理硬盘（FlushFileBuffers），确保所有数据已离开系统缓存落盘
                    dstStream.Flush(flushToDisk: true);
                }

                copySw.Stop();
                double writeSpeed = (totalCopied / (1024.0 * 1024.0)) / Math.Max(copySw.Elapsed.TotalSeconds, 0.001);
                item.WriteSpeedMBps = writeSpeed;
                if (item.ReadSpeedMBps <= 0) item.ReadSpeedMBps = writeSpeed;

                if (totalCopied != origLength)
                {
                    throw new IOException($"复制字节数不匹配：预期 {origLength}，实际 {totalCopied}");
                }

                sourceHash = FinalizeHash(sha256, crc32);
            }

            // 阶段 2：回读临时文件进行完整数据校验（保证写入 NAND 的数据与源数据 100% 一致）
            item.Status = FileRefreshStatus.Verifying;
            item.Message = $"正在 {options.HashAlgorithm} 回读校验...";
            string verifyHash = ComputeFileHash(tempPath!, options.HashAlgorithm, buffer, pauseEvent, ct);

            if (!string.Equals(sourceHash, verifyHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"数据校验失败！源哈希={sourceHash}，副本哈希={verifyHash}，已中止替换以保护原文件！");
            }

            // 二次核对源文件在刷新期间未被外部修改
            var recheck = new FileInfo(targetPath);
            if (!recheck.Exists || recheck.Length != origLength || recheck.LastWriteTimeUtc != origLastWriteUtc)
            {
                item.Status = FileRefreshStatus.SkippedLockedOrSystem;
                item.Message = "源文件在刷新期间被外部修改，已放弃替换以防覆盖新数据";
                log?.Invoke($"[并发修改跳过] {item.RelativePath}");
                SafeDeleteFile(tempPath);
                return item.Status;
            }

            // 阶段 3：计算并准备目标时间戳
            DateTime finalLastWriteUtc = options.PostTimestampMode switch
            {
                PostRefreshTimestampMode.SetToNow => DateTime.UtcNow,
                PostRefreshTimestampMode.CustomTime => options.CustomPostLocalTime.ToUniversalTime(),
                _ => origLastWriteUtc
            };
            DateTime finalCreationUtc = (options.PostTimestampMode == PostRefreshTimestampMode.CustomTime && options.CustomTimeAlsoUpdatesCreation)
                ? options.CustomPostLocalTime.ToUniversalTime()
                : origCreationUtc;

            // 先在临时文件上还原普通属性（移除 Hidden/Temporary，恢复原非 ReadOnly 属性）
            FileAttributes cleanAttrs = origAttrs & ~FileAttributes.ReadOnly;
            try { File.SetAttributes(tempPath!, cleanAttrs == 0 ? FileAttributes.Normal : cleanAttrs); } catch { }
            try
            {
                File.SetCreationTimeUtc(tempPath!, finalCreationUtc);
                File.SetLastWriteTimeUtc(tempPath!, finalLastWriteUtc);
                File.SetLastAccessTimeUtc(tempPath!, origLastAccessUtc);
            }
            catch { }

            // 如果原文件带只读属性，ReplaceFileW 前需临时移除只读属性，finally 中会还原
            if ((origAttrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(targetPath, origAttrs & ~FileAttributes.ReadOnly);
                clearedReadOnly = true;
            }

            // 阶段 4：Win32 ReplaceFileW 原子替换（内核级原子交换，带 .cdrbak 备份）
            item.Status = FileRefreshStatus.Swapping;
            item.Message = "正在原子替换...";
            Win32SafeFile.AtomicReplace(targetPath, tempPath!, backupPath!);
            tempPath = null; // temp 已经原子变为 targetPath

            // 确保最终文件时间戳与用户设定完全一致（ReplaceFileW 默认继承原 CreationTime）
            try
            {
                File.SetCreationTimeUtc(targetPath, finalCreationUtc);
                File.SetLastWriteTimeUtc(targetPath, finalLastWriteUtc);
                File.SetLastAccessTimeUtc(targetPath, origLastAccessUtc);
            }
            catch { }

            // 还原原文件的 ReadOnly 等属性
            if (clearedReadOnly)
            {
                try { File.SetAttributes(targetPath, origAttrs); } catch { }
                clearedReadOnly = false;
            }

            // 删除已经完成使命的旧备份 .cdrbak（即使此时断电，targetPath 也是完整的新文件）
            SafeDeleteFile(backupPath);
            backupPath = null;

            // 阶段 5：记录断点进度
            _progressStore.RecordCompleted(targetPath, origLength, origLastWriteUtc, sourceHash);

            item.DisplayTime = options.FilterTimeField == TimeFieldType.LastWriteTime
                ? finalLastWriteUtc.ToLocalTime()
                : finalCreationUtc.ToLocalTime();
            item.Status = FileRefreshStatus.Completed;
            item.Message = $"刷新成功 ({options.HashAlgorithm}: {sourceHash[..Math.Min(8, sourceHash.Length)]})";
            log?.Invoke($"[刷新成功] {item.RelativePath} | {item.SizeText} | 写 {item.WriteSpeedMBps:F0} MB/s | 校验通过");
            return item.Status;
        }
        catch (OperationCanceledException)
        {
            SafeDeleteFile(tempPath);
            if (clearedReadOnly && File.Exists(targetPath))
            {
                try { File.SetAttributes(targetPath, origAttrs); } catch { }
            }
            item.Status = FileRefreshStatus.Pending;
            item.Message = "已安全中止（原文件未受影响）";
            throw;
        }
        catch (Exception ex)
        {
            SafeDeleteFile(tempPath);
            if (clearedReadOnly && File.Exists(targetPath))
            {
                try { File.SetAttributes(targetPath, origAttrs); } catch { }
            }
            item.Status = FileRefreshStatus.Failed;
            item.Message = ex.Message;
            log?.Invoke($"[刷新失败] {item.RelativePath}: {ex.Message}");
            return item.Status;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string ComputeFileHash(
        string filePath,
        HashAlgorithmType algo,
        byte[] buffer,
        ManualResetEventSlim pauseEvent,
        CancellationToken ct)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
        using var sha256 = algo == HashAlgorithmType.Sha256 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        var crc32 = algo == HashAlgorithmType.Crc32 ? new FastCrc32() : null;

        int read;
        while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
        {
            pauseEvent.Wait(ct);
            ct.ThrowIfCancellationRequested();
            UpdateHash(sha256, crc32, buffer.AsSpan(0, read));
        }

        return FinalizeHash(sha256, crc32);
    }

    private static void UpdateHash(IncrementalHash? sha256, FastCrc32? crc32, ReadOnlySpan<byte> data)
    {
        if (sha256 is not null) sha256.AppendData(data);
        else crc32!.Append(data);
    }

    private static string FinalizeHash(IncrementalHash? sha256, FastCrc32? crc32)
    {
        if (sha256 is not null) return Convert.ToHexString(sha256.GetHashAndReset());
        return crc32!.GetHexHashAndReset();
    }

    private static void SafeDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (File.Exists(path))
            {
                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
                File.Delete(path);
            }
        }
        catch { }
    }
}
