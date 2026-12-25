using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Security.Cryptography;

namespace ColdDataRefresher.Core;

public sealed class ColdDataEngine
{
    private const int BufferSize = 4 * 1024 * 1024; // 4 MB 大缓冲（4KB 扇区整数倍）

    // 仅允许通过 SetFileAttributes 安全还原的标准可写文件属性位（过滤内核只读状态位，防止 SetAttributes 异常）
    private const FileAttributes SettableAttributesMask =
        FileAttributes.Hidden |
        FileAttributes.System |
        FileAttributes.Archive |
        FileAttributes.NotContentIndexed;

    private readonly ProgressStore _progressStore;
    private readonly object _spaceLock = new();
    private readonly Dictionary<string, long> _reservedBytesByDrive = new(StringComparer.OrdinalIgnoreCase);

    public ColdDataEngine(ProgressStore progressStore)
    {
        _progressStore = progressStore;
    }

    private readonly record struct ScanEntry(
        string FullPath,
        bool IsDirectory,
        FileAttributes Attributes,
        long Length,
        DateTime LastWriteUtc,
        DateTime CreationUtc);

    /// <summary>
    /// 使用 .NET 8 FileSystemEnumerable 零额外系统调用高速扫描目标目录，
    /// 同时顺手记录遇到的残留临时/备份文件（.cdrtmp/.cdrbak/.cdrmeta），供刷新启动时 0 秒精准自检。
    /// </summary>
    public Task<List<ColdFileItem>> ScanAsync(
        RefreshOptions options,
        Action<int, long, string>? onScanProgress = null,
        Action<string>? log = null,
        CancellationToken ct = default,
        List<string>? detectedArtifacts = null)
    {
        return Task.Run(() =>
        {
            var results = new List<ColdFileItem>();
            string root = Path.GetFullPath(options.TargetDirectory);
            string extRoot = Win32SafeFile.ToExtendedPath(root);
            if (!Directory.Exists(extRoot))
                throw new DirectoryNotFoundException($"目标目录不存在: {root}");

            long minBytes = (long)Math.Max(0, options.MinFileSizeMB * 1024.0 * 1024.0);
            DateTime? cutoffUtc = options.TimeFilterMode switch
            {
                TimeFilterMode.OlderThanDays when options.ColdDays > 0 => DateTime.UtcNow.AddDays(-options.ColdDays),
                TimeFilterMode.BeforeSpecificDate => options.CutoffLocalTime.ToUniversalTime(),
                _ => null
            };

            var enumOptions = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                ReturnSpecialDirectories = false,
                AttributesToSkip = 0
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
                string extCurrentDir = Win32SafeFile.ToExtendedPath(currentDir);

                IEnumerable<ScanEntry> entries;
                try
                {
                    entries = new FileSystemEnumerable<ScanEntry>(
                        extCurrentDir,
                        (ref FileSystemEntry e) => new ScanEntry(
                            e.ToFullPath(),
                            e.IsDirectory,
                            e.Attributes,
                            e.IsDirectory ? 0L : e.Length,
                            e.LastWriteTimeUtc.UtcDateTime,
                            e.CreationTimeUtc.UtcDateTime),
                        enumOptions);
                }
                catch (Exception ex)
                {
                    log?.Invoke($"[跳过无权限目录] {currentDir} ({ex.Message})");
                    continue;
                }

                try
                {
                    foreach (var entry in entries)
                    {
                        ct.ThrowIfCancellationRequested();

                        if (entry.IsDirectory)
                        {
                            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                                continue;

                            string subDir = StripExtendedPrefix(entry.FullPath);
                            string dirName = Path.GetFileName(subDir);
                            if (options.ExcludeCommonSystemDirs && Win32SafeFile.DefaultExcludedDirNames.Contains(dirName))
                                continue;

                            stack.Push(subDir);
                            continue;
                        }

                        scannedCount++;
                        string filePath = StripExtendedPrefix(entry.FullPath);

                        if (Win32SafeFile.IsTempOrBackupFile(filePath))
                        {
                            detectedArtifacts?.Add(filePath);
                            continue;
                        }

                        FileAttributes attrs = entry.Attributes;
                        if (Win32SafeFile.IsUnsafeOrCloudPlaceholder(attrs, options.SkipCompressed))
                            continue;

                        if (options.SkipSystemAndHidden &&
                            ((attrs & FileAttributes.System) != 0 || (attrs & FileAttributes.Hidden) != 0))
                            continue;

                        if (options.SkipReadOnly && (attrs & FileAttributes.ReadOnly) != 0)
                            continue;

                        long size = entry.Length;
                        if (size <= 0 || size < minBytes)
                            continue;

                        DateTime targetTimeUtc = options.FilterTimeField == TimeFieldType.LastWriteTime
                            ? entry.LastWriteUtc
                            : entry.CreationUtc;

                        if (cutoffUtc.HasValue && targetTimeUtc >= cutoffUtc.Value)
                            continue;

                        bool alreadyDone = options.SkipAlreadyRefreshed &&
                                           _progressStore.IsAlreadyRefreshed(filePath, size, entry.LastWriteUtc);

                        string rel = Path.GetRelativePath(root, filePath);
                        var item = new ColdFileItem
                        {
                            FullPath = filePath,
                            RelativePath = rel,
                            SizeBytes = size,
                            OriginalLastWriteUtc = entry.LastWriteUtc,
                            OriginalCreationUtc = entry.CreationUtc,
                            DisplayTime = targetTimeUtc.ToLocalTime(),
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
                }
                catch (Exception ex)
                {
                    log?.Invoke($"[跳过无权限目录] {currentDir} ({ex.Message})");
                }
            }

            onScanProgress?.Invoke(scannedCount, matchedBytes, "扫描完成");
            return results;
        }, ct);
    }

    /// <summary>
    /// 纯只读测速验证模式（绝对零写入、不创建临时文件、不修改任何文件属性/时间戳/断点库）：
    /// 使用 FILE_FLAG_NO_BUFFERING 绕过系统页缓存真实测量 SSD 物理读速，便于刷新前筛选与刷新后对比提速效果。
    /// </summary>
    public async Task<ReadOnlyBenchmarkSummary> ReadOnlyBenchmarkAsync(
        IList<ColdFileItem> items,
        RefreshOptions options,
        bool fullFileRead,
        ManualResetEventSlim pauseEvent,
        Action<ProgressSnapshot>? onProgress = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        using var sleepGuard = Win32SafeFile.PreventSystemSleep();

        string extRoot = Win32SafeFile.ToExtendedPath(Path.GetFullPath(options.TargetDirectory));
        var volInfo = Win32SafeFile.InspectVolume(options.TargetDirectory);
        string scopeText = fullFileRead ? "全文件物理直读" : $"采样前 {Math.Clamp(options.ProbeSampleMB, 1, 64)} MB";
        log?.Invoke($"[只读测速开始] 卷：{volInfo.RootPath} ({volInfo.SummaryText}) | 模式：{scopeText} | 绕过页缓存={(options.UseNoBufferingDirectRead ? "开启" : "关闭")} | 零写入保证");

        var targets = items.Where(x => x.IsSelected).ToList();
        int totalFiles = targets.Count;
        long sampleLimitBytes = (long)Math.Clamp(options.ProbeSampleMB, 1, 64) * 1024 * 1024;
        long totalTargetBytes = targets.Sum(x => fullFileRead ? x.SizeBytes : Math.Min(x.SizeBytes, sampleLimitBytes));

        int processedFiles = 0;
        int testedFiles = 0;
        int directReadFiles = 0;
        int slowFiles = 0;
        int errorFiles = 0;
        long totalBytesRead = 0;
        long skippedBytes = 0;

        var statsLock = new object();
        double minSpeed = double.MaxValue;
        double maxSpeed = 0;
        double sumSpeed = 0;
        int comparedFiles = 0;
        double sumBefore = 0;
        double sumAfter = 0;

        var reportGate = new object();
        var lastReportSw = Stopwatch.StartNew();
        long lastActiveTimestamp = Stopwatch.GetTimestamp();
        TimeSpan activeElapsed = TimeSpan.Zero;
        string currentFileName = string.Empty;
        double currentFilePercent = 0;
        double instantSpeedMBps = 0;

        void UpdateAndEmitProgress(string? fileName = null, double? filePct = null, double? speedMBps = null, bool force = false)
        {
            lock (reportGate)
            {
                long nowTs = Stopwatch.GetTimestamp();
                if (pauseEvent.IsSet)
                {
                    activeElapsed += Stopwatch.GetElapsedTime(lastActiveTimestamp, nowTs);
                }
                lastActiveTimestamp = nowTs;

                if (fileName is not null) currentFileName = fileName;
                if (filePct.HasValue) currentFilePercent = filePct.Value;
                if (speedMBps.HasValue) instantSpeedMBps = speedMBps.Value;

                if (!force && lastReportSw.ElapsedMilliseconds < 120) return;
                lastReportSw.Restart();

                long readDone = Interlocked.Read(ref totalBytesRead);
                long skipped = Interlocked.Read(ref skippedBytes);
                long doneTotal = readDone + skipped;
                long remaining = Math.Max(0, totalTargetBytes - doneTotal);

                TimeSpan? eta = null;
                if (readDone > 0 && remaining > 0 && activeElapsed.TotalSeconds > 0.3)
                {
                    double bytesPerSec = readDone / activeElapsed.TotalSeconds;
                    if (bytesPerSec > 0)
                        eta = TimeSpan.FromSeconds(remaining / bytesPerSec);
                }

                onProgress?.Invoke(new ProgressSnapshot
                {
                    TotalFiles = totalFiles,
                    ProcessedFiles = Volatile.Read(ref processedFiles),
                    CompletedFiles = Volatile.Read(ref testedFiles),
                    SkippedFiles = Volatile.Read(ref slowFiles),
                    FailedFiles = Volatile.Read(ref errorFiles),
                    TotalBytes = totalTargetBytes,
                    ProcessedBytes = doneTotal,
                    ActualWrittenBytes = readDone,
                    SkippedBytes = skipped,
                    CurrentFilePercent = currentFilePercent,
                    CurrentFileName = currentFileName,
                    InstantSpeedMBps = instantSpeedMBps,
                    Elapsed = activeElapsed,
                    EstimatedRemaining = eta
                });
            }
        }

        UpdateAndEmitProgress(force: true);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int driveDisconnected = 0;
        int concurrency = Math.Clamp(options.MaxConcurrency, 1, 4);

        try
        {
            await Parallel.ForEachAsync(targets, new ParallelOptions
            {
                MaxDegreeOfParallelism = concurrency,
                CancellationToken = linkedCts.Token
            }, async (item, token) =>
            {
                await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    pauseEvent.Wait(token);

                    FileRefreshStatus origStatus = item.Status;
                    bool isPostRefresh = origStatus == FileRefreshStatus.Completed;
                    long expectedBytes = fullFileRead ? item.SizeBytes : Math.Min(item.SizeBytes, sampleLimitBytes);
                    long reportedForFile = 0;

                    try
                    {
                        string extPath = Win32SafeFile.ToExtendedPath(item.FullPath);
                        if (!File.Exists(extPath))
                        {
                            Interlocked.Add(ref skippedBytes, expectedBytes);
                            Interlocked.Increment(ref errorFiles);
                            item.Message = "[只读测速] 文件已不存在";
                            return;
                        }

                        var attrs = File.GetAttributes(extPath);
                        string? unsafeReason = Win32SafeFile.GetUnsafeFileReason(attrs, skipCompressed: false);
                        if (unsafeReason is not null && (attrs & FileAttributes.Compressed) == 0)
                        {
                            Interlocked.Add(ref skippedBytes, expectedBytes);
                            item.Message = $"[只读测速跳过] {unsafeReason}";
                            return;
                        }

                        item.Status = FileRefreshStatus.Probing;
                        item.Message = fullFileRead ? "正在只读全量测速..." : "正在只读采样测速...";

                        var readSw = Stopwatch.StartNew();
                        long bytesReadThisFile = 0;

                        Win32SafeFile.ReadDirectFromDisk(
                            item.FullPath,
                            BufferSize,
                            chunk =>
                            {
                                if (!pauseEvent.IsSet)
                                {
                                    readSw.Stop();
                                    pauseEvent.Wait(token);
                                    readSw.Start();
                                }

                                long toCount = fullFileRead
                                    ? chunk.Length
                                    : Math.Min(chunk.Length, expectedBytes - bytesReadThisFile);

                                if (toCount > 0)
                                {
                                    bytesReadThisFile += toCount;
                                    long add = Math.Min(toCount, Math.Max(0, expectedBytes - reportedForFile));
                                    if (add > 0)
                                    {
                                        reportedForFile += add;
                                        Interlocked.Add(ref totalBytesRead, add);
                                    }

                                    double curSec = Math.Max(readSw.Elapsed.TotalSeconds, 0.0005);
                                    double curSpeed = (bytesReadThisFile / (1024.0 * 1024.0)) / curSec;
                                    double pct = expectedBytes > 0 ? Math.Min(100.0, bytesReadThisFile * 100.0 / expectedBytes) : 100.0;
                                    UpdateAndEmitProgress($"[只读测速] {item.RelativePath}", pct, curSpeed);
                                }

                                return fullFileRead || bytesReadThisFile < expectedBytes;
                            },
                            preferNoBuffering: options.UseNoBufferingDirectRead,
                            out bool usedNoBuf,
                            token);

                        readSw.Stop();
                        double elapsedSec = Math.Max(readSw.Elapsed.TotalSeconds, 0.0005);
                        double speedMBps = (bytesReadThisFile / (1024.0 * 1024.0)) / elapsedSec;

                        item.ReadSpeedMBps = speedMBps;
                        if (isPostRefresh)
                            item.PostRefreshReadSpeedMBps = speedMBps;
                        else
                            item.BaselineReadSpeedMBps = speedMBps;

                        string modeTag = usedNoBuf ? "物理直读" : "缓冲读";
                        bool isSlow = speedMBps < options.SpeedThresholdMBps;

                        if (isPostRefresh && item.BaselineReadSpeedMBps > 0)
                        {
                            double ratio = speedMBps / Math.Max(item.BaselineReadSpeedMBps, 0.1);
                            item.Message = $"刷新后{modeTag} {speedMBps:F0} MB/s（刷新前 {item.BaselineReadSpeedMBps:F0} MB/s，变化 {ratio:F2}x）";
                            log?.Invoke($"[复测对比] {item.RelativePath} | {item.BaselineReadSpeedMBps:F0} → {speedMBps:F0} MB/s ({ratio:F2}x)");
                        }
                        else if (isPostRefresh)
                        {
                            item.Message = $"刷新后{modeTag} {speedMBps:F0} MB/s（只读验证通过）";
                            log?.Invoke($"[刷新后测速] {item.RelativePath} | {modeTag} {speedMBps:F0} MB/s");
                        }
                        else
                        {
                            string advice = isSlow ? $"低于阈值 {options.SpeedThresholdMBps:F0} MB/s，建议刷新" : "速度正常";
                            item.Message = $"只读{modeTag} {speedMBps:F0} MB/s（{advice}）";
                            log?.Invoke($"[只读测速] {item.RelativePath} | {modeTag} {speedMBps:F0} MB/s | {advice}");
                        }

                        Interlocked.Increment(ref testedFiles);
                        if (usedNoBuf) Interlocked.Increment(ref directReadFiles);
                        if (isSlow) Interlocked.Increment(ref slowFiles);

                        lock (statsLock)
                        {
                            sumSpeed += speedMBps;
                            if (speedMBps < minSpeed) minSpeed = speedMBps;
                            if (speedMBps > maxSpeed) maxSpeed = speedMBps;
                            if (isPostRefresh && item.BaselineReadSpeedMBps > 0)
                            {
                                comparedFiles++;
                                sumBefore += item.BaselineReadSpeedMBps;
                                sumAfter += speedMBps;
                            }
                        }

                        long left = expectedBytes - reportedForFile;
                        if (left > 0) Interlocked.Add(ref skippedBytes, left);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        long left = expectedBytes - reportedForFile;
                        if (left > 0) Interlocked.Add(ref skippedBytes, left);
                        Interlocked.Increment(ref errorFiles);
                        item.Message = $"[只读测速失败/疑似坏块] {ex.Message}";
                        log?.Invoke($"[只读测速失败] {item.RelativePath}: {ex.Message}");

                        if (!Directory.Exists(extRoot))
                        {
                            if (Interlocked.Exchange(ref driveDisconnected, 1) == 0)
                            {
                                log?.Invoke("[紧急熔断] 检测到目标目录/磁盘已断开，已立即中止只读测速！");
                                linkedCts.Cancel();
                            }
                        }
                    }
                    finally
                    {
                        // 只读模式绝不破坏文件原有刷新状态（Pending 保持 Pending，Completed 保持 Completed）
                        item.Status = origStatus;
                        Interlocked.Increment(ref processedFiles);
                        UpdateAndEmitProgress(force: true);
                    }
                }, token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref driveDisconnected) == 1 && !ct.IsCancellationRequested)
        {
            throw new IOException("检测到目标磁盘已断开或掉盘，已安全熔断中止只读测速。");
        }

        UpdateAndEmitProgress(force: true);

        TimeSpan finalElapsed;
        lock (reportGate) finalElapsed = activeElapsed;

        int tested = Volatile.Read(ref testedFiles);
        return new ReadOnlyBenchmarkSummary
        {
            TestedFiles = tested,
            DirectReadFiles = Volatile.Read(ref directReadFiles),
            SlowFiles = Volatile.Read(ref slowFiles),
            ErrorFiles = Volatile.Read(ref errorFiles),
            TotalBytesRead = Interlocked.Read(ref totalBytesRead),
            AverageSpeedMBps = tested > 0 ? sumSpeed / tested : 0,
            MinSpeedMBps = tested > 0 ? minSpeed : 0,
            MaxSpeedMBps = tested > 0 ? maxSpeed : 0,
            ComparedFiles = comparedFiles,
            AvgBeforeSpeedMBps = comparedFiles > 0 ? sumBefore / comparedFiles : 0,
            AvgAfterSpeedMBps = comparedFiles > 0 ? sumAfter / comparedFiles : 0,
            Elapsed = finalElapsed
        };
    }

    /// <summary>
    /// 执行冷数据刷新：获取卷级互斥锁 → 防休眠 → 精准自检残留（复用扫描记录实现 0 秒启动）→ 按并发度安全原子刷新（带全局温控冷却与掉盘熔断）。
    /// </summary>
    public async Task RefreshAsync(
        IList<ColdFileItem> items,
        RefreshOptions options,
        ManualResetEventSlim pauseEvent,
        Action<ProgressSnapshot>? onProgress = null,
        Action<string>? log = null,
        CancellationToken ct = default,
        IReadOnlyCollection<string>? preScannedArtifacts = null)
    {
        using var volumeLock = Win32SafeFile.AcquireVolumeLock(options.TargetDirectory);
        using var sleepGuard = Win32SafeFile.PreventSystemSleep();

        string extRoot = Win32SafeFile.ToExtendedPath(Path.GetFullPath(options.TargetDirectory));
        var volInfo = Win32SafeFile.InspectVolume(options.TargetDirectory);
        bool effectiveIgnoreAcl = options.IgnoreAclAndMergeErrors || !volInfo.IsNtfs;
        log?.Invoke($"[存储检测] 目标卷：{volInfo.RootPath} ({volInfo.SummaryText}) | 直读绕过缓存={(options.UseNoBufferingDirectRead ? "开启" : "关闭")} | 严格保留ACL={(effectiveIgnoreAcl ? "关闭" : "开启")}");

        // 若扫描阶段已顺手收集残留文件，则直接精准恢复/清理（百万文件盘 0 秒启动！）；否则执行全目录恢复扫描
        RecoveryReport recovery = preScannedArtifacts is not null
            ? RecoveryManager.RecoverSpecificFiles(preScannedArtifacts, log, ct)
            : RecoveryManager.RecoverAndClean(
                options.TargetDirectory,
                log,
                ct,
                excludeCommonSystemDirs: options.ExcludeCommonSystemDirs,
                acquireVolumeLock: false);

        if (recovery.RestoredBackups > 0 || recovery.DeletedTempFiles > 0 ||
            recovery.DeletedBackupFiles > 0 || recovery.PreservedSuspiciousBackups > 0)
        {
            log?.Invoke($"[启动自检] 恢复备份 {recovery.RestoredBackups} 个，安全保留可疑备份 {recovery.PreservedSuspiciousBackups} 个，清理临时文件 {recovery.DeletedTempFiles} 个，清理旧备份 {recovery.DeletedBackupFiles} 个。");
        }

        var targets = items.Where(x => x.IsSelected && x.Status == FileRefreshStatus.Pending).ToList();
        int totalFiles = targets.Count;
        long totalBytes = targets.Sum(x => x.SizeBytes);

        int processedFiles = 0;
        int completedFiles = 0;
        int skippedFiles = 0;
        int failedFiles = 0;
        long actualWrittenBytes = 0;
        long skippedBytes = 0;

        long cooldownThresholdBytes = options.CooldownAfterGB > 0
            ? (long)(options.CooldownAfterGB * 1024.0 * 1024.0 * 1024.0)
            : 0;
        long bytesSinceCooldown = 0;
        var cooldownLock = new object();
        using var cooldownGate = new ManualResetEventSlim(true);

        int concurrency = Math.Clamp(options.MaxConcurrency, 1, 4);

        string currentFileName = string.Empty;
        double currentFilePercent = 0;
        double instantSpeedMBps = 0;
        var reportGate = new object();
        var lastReportSw = Stopwatch.StartNew();
        long lastActiveTimestamp = Stopwatch.GetTimestamp();
        TimeSpan activeElapsed = TimeSpan.Zero;

        void UpdateAndEmitProgress(string? fileName = null, double? filePct = null, double? speedMBps = null, bool force = false)
        {
            lock (reportGate)
            {
                // 仅在未暂停时累计有效耗时，避免暂停后 ETA 失真
                long nowTs = Stopwatch.GetTimestamp();
                if (pauseEvent.IsSet)
                {
                    activeElapsed += Stopwatch.GetElapsedTime(lastActiveTimestamp, nowTs);
                }
                lastActiveTimestamp = nowTs;

                if (fileName is not null) currentFileName = fileName;
                if (filePct.HasValue) currentFilePercent = filePct.Value;
                if (speedMBps.HasValue) instantSpeedMBps = speedMBps.Value;

                if (!force && lastReportSw.ElapsedMilliseconds < 120) return;
                lastReportSw.Restart();

                long written = Interlocked.Read(ref actualWrittenBytes);
                long skipped = Interlocked.Read(ref skippedBytes);
                long doneTotal = written + skipped;
                long remaining = Math.Max(0, totalBytes - doneTotal);

                TimeSpan? eta = null;
                if (written > 0 && remaining > 0 && activeElapsed.TotalSeconds > 0.5)
                {
                    double writeBytesPerSec = written / activeElapsed.TotalSeconds;
                    if (writeBytesPerSec > 0)
                        eta = TimeSpan.FromSeconds(remaining / writeBytesPerSec);
                }

                onProgress?.Invoke(new ProgressSnapshot
                {
                    TotalFiles = totalFiles,
                    ProcessedFiles = Volatile.Read(ref processedFiles),
                    CompletedFiles = Volatile.Read(ref completedFiles),
                    SkippedFiles = Volatile.Read(ref skippedFiles),
                    FailedFiles = Volatile.Read(ref failedFiles),
                    TotalBytes = totalBytes,
                    ProcessedBytes = doneTotal,
                    ActualWrittenBytes = written,
                    SkippedBytes = skipped,
                    CurrentFilePercent = currentFilePercent,
                    CurrentFileName = currentFileName,
                    InstantSpeedMBps = instantSpeedMBps,
                    Elapsed = activeElapsed,
                    EstimatedRemaining = eta
                });
            }
        }

        UpdateAndEmitProgress(force: true);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int driveDisconnected = 0;

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = concurrency,
            CancellationToken = linkedCts.Token
        };

        try
        {
            await Parallel.ForEachAsync(targets, parallelOptions, async (item, token) =>
            {
                token.ThrowIfCancellationRequested();
                pauseEvent.Wait(token);
                cooldownGate.Wait(token);

                // 若开启了批间温控冷却（多并发下通过 cooldownGate 同步暂停全部工作线程，真正释放 SLC 缓存与降温）
                if (cooldownThresholdBytes > 0 && options.CooldownSeconds > 0)
                {
                    bool triggerCooldown = false;
                    lock (cooldownLock)
                    {
                        if (bytesSinceCooldown >= cooldownThresholdBytes && cooldownGate.IsSet)
                        {
                            bytesSinceCooldown = 0;
                            cooldownGate.Reset();
                            triggerCooldown = true;
                        }
                    }

                    if (triggerCooldown)
                    {
                        try
                        {
                            log?.Invoke($"[温控冷却] 已连续写入 {options.CooldownAfterGB:F1} GB，全体工作线程暂停 {options.CooldownSeconds} 秒以释放 SLC 缓存并降温...");
                            UpdateAndEmitProgress(fileName: $"SSD 温控冷却中 ({options.CooldownSeconds}s)...", speedMBps: 0, force: true);
                            await Task.Delay(TimeSpan.FromSeconds(options.CooldownSeconds), token).ConfigureAwait(false);
                        }
                        finally
                        {
                            cooldownGate.Set();
                        }
                    }
                    else
                    {
                        cooldownGate.Wait(token);
                    }
                }

                await Task.Run(() =>
                {
                    pauseEvent.Wait(token);
                    token.ThrowIfCancellationRequested();

                    long fileReportedBytes = 0;
                    var result = RefreshSingleFile(
                        item,
                        options,
                        effectiveIgnoreAcl,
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
                                    Interlocked.Add(ref actualWrittenBytes, add);
                                    if (cooldownThresholdBytes > 0)
                                        Interlocked.Add(ref bytesSinceCooldown, add);
                                }
                            }
                            UpdateAndEmitProgress(item.RelativePath, filePct, speedMBps);
                        },
                        log,
                        token);

                    long left = item.SizeBytes - fileReportedBytes;
                    if (left > 0)
                    {
                        if (result == FileRefreshStatus.Completed)
                            Interlocked.Add(ref actualWrittenBytes, left);
                        else
                            Interlocked.Add(ref skippedBytes, left);
                    }

                    Interlocked.Increment(ref processedFiles);
                    if (result == FileRefreshStatus.Completed)
                    {
                        Interlocked.Increment(ref completedFiles);
                    }
                    else if (result == FileRefreshStatus.Failed)
                    {
                        Interlocked.Increment(ref failedFiles);
                        // 掉盘熔断检测：若失败且目标根目录已消失，立即熔断中止剩余队列！
                        if (!Directory.Exists(extRoot))
                        {
                            if (Interlocked.Exchange(ref driveDisconnected, 1) == 0)
                            {
                                log?.Invoke("[紧急熔断] 检测到目标目录/磁盘已断开（疑似外置 SSD 掉盘），已立即安全中止后续任务！");
                                linkedCts.Cancel();
                            }
                        }
                    }
                    else
                    {
                        Interlocked.Increment(ref skippedFiles);
                    }

                    UpdateAndEmitProgress(force: true);
                }, token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref driveDisconnected) == 1 && !ct.IsCancellationRequested)
        {
            throw new IOException("检测到目标磁盘已断开或掉盘，已安全熔断中止刷新任务（已完成文件无损，未完成文件未受影响）。");
        }

        UpdateAndEmitProgress(force: true);
    }

    /// <summary>
    /// 单个文件的防丢数据安全刷新：
    /// 1. 打开只读防写锁句柄 (FileShare.Read) 并读取内核级安全快照（硬链接数 / ChangeTime / 属性）
    /// 2. 跨并发线程预留磁盘空间（防止多并发写爆盘）
    /// 3. 可选无缓冲直读测速探针（绕过 OS 页缓存真实测速，暂停时自动停表）
    /// 4. 流式复制到同目录临时文件 (.cdrtmp，超长名自动配 .cdrmeta) + 限速 + FlushToDisk 强制落盘
    /// 5. 保持源句柄锁定的同时，用 FILE_FLAG_NO_BUFFERING 绕过缓存从 SSD 物理回读完整校验哈希
    /// 6. 提前将过滤后的安全属性/时间写入 .cdrtmp → 复核源句柄 ChangeTime/LastWrite/Size 零变更 → 释放源句柄
    /// 7. 微秒内调用 Win32 ReplaceFileW（遇杀软短暂占用时先复核源文件未变再退避重试）
    /// 8. Fail-Closed 核验 .cdrbak 快照一致 + 刷新目标文件元数据落盘 + 确认目标存在完整后再重试删除 .cdrbak
    /// </summary>
    public FileRefreshStatus RefreshSingleFile(
        ColdFileItem item,
        RefreshOptions options,
        bool effectiveIgnoreAcl,
        ManualResetEventSlim pauseEvent,
        Action<long, double, double>? onBytesProgress,
        Action<string>? log,
        CancellationToken ct)
    {
        string targetPath = item.FullPath;
        string extTarget = Win32SafeFile.ToExtendedPath(targetPath);

        string? tempPath = null;
        string? backupPath = null;
        string? metaPath = null;
        string? reservedDrive = null;
        long reservedBytes = 0;

        bool clearedReadOnly = false;
        FileAttributes origAttrs = FileAttributes.Normal;

        byte[] bufferA = ArrayPool<byte>.Shared.Rent(BufferSize);
        byte[] bufferB = ArrayPool<byte>.Shared.Rent(BufferSize);
        byte[]? probeCache = null;
        Task? copyHashTask = null;

        try
        {
            if (!File.Exists(extTarget))
            {
                item.Status = FileRefreshStatus.SkippedLockedOrSystem;
                item.Message = "文件已不存在";
                return item.Status;
            }

            // 先检查基础属性（避免对云端占位文件调用 CreateFile 触发云盘自动下载）
            FileAttributes preAttrs;
            try { preAttrs = File.GetAttributes(extTarget); }
            catch (Exception ex)
            {
                item.Status = FileRefreshStatus.SkippedLockedOrSystem;
                item.Message = $"无法读取文件属性: {ex.Message}";
                return item.Status;
            }

            string? preUnsafeReason = Win32SafeFile.GetUnsafeFileReason(preAttrs, options.SkipCompressed);
            if (preUnsafeReason is not null)
            {
                item.Status = FileRefreshStatus.SkippedLockedOrSystem;
                item.Message = $"{preUnsafeReason}，已安全跳过";
                return item.Status;
            }

            if (options.SkipReadOnly && (preAttrs & FileAttributes.ReadOnly) != 0)
            {
                item.Status = FileRefreshStatus.SkippedLockedOrSystem;
                item.Message = "只读文件，按配置跳过";
                return item.Status;
            }

            // 打开只读防写锁句柄：从此刻起直到阶段 4 替换前一微秒，任何外部进程均无法写入或删除源文件！
            FileStream srcStream;
            try
            {
                srcStream = new FileStream(
                    extTarget,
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

            long origLength;
            DateTime origCreationUtc;
            DateTime origLastWriteUtc;
            DateTime origLastAccessUtc;
            FileSafetySnapshot initialSnapshot;
            DateTime finalCreationUtc;
            DateTime finalLastWriteUtc;
            string sourceHash;
            bool verifiedDirect = false;

            using (srcStream)
            {
                if (!Win32SafeFile.TryGetFileSafetySnapshot(srcStream.SafeFileHandle, out initialSnapshot))
                {
                    item.Status = FileRefreshStatus.SkippedLockedOrSystem;
                    item.Message = "无法读取文件内核元数据，已安全跳过";
                    return item.Status;
                }

                origAttrs = initialSnapshot.Attributes;
                string? handleUnsafeReason = Win32SafeFile.GetUnsafeFileReason(origAttrs, options.SkipCompressed);
                if (handleUnsafeReason is not null)
                {
                    item.Status = FileRefreshStatus.SkippedLockedOrSystem;
                    item.Message = $"{handleUnsafeReason}，已安全跳过";
                    return item.Status;
                }

                // 关键安全检查：跳过硬链接文件（nNumberOfLinks > 1），防止 ReplaceFileW 断开硬链接关联
                if (initialSnapshot.NumberOfLinks > 1)
                {
                    item.Status = FileRefreshStatus.SkippedLockedOrSystem;
                    item.Message = $"硬链接文件（链接数={initialSnapshot.NumberOfLinks}），已安全跳过防止破坏链接";
                    log?.Invoke($"[硬链接跳过] {item.RelativePath} (Links={initialSnapshot.NumberOfLinks})");
                    return item.Status;
                }

                origLength = initialSnapshot.FileSize;
                if (origLength <= 0)
                {
                    item.Status = FileRefreshStatus.SkippedLockedOrSystem;
                    item.Message = "空文件，跳过";
                    return item.Status;
                }

                origCreationUtc = DateTime.FromFileTimeUtc(initialSnapshot.CreationTimeTicks);
                origLastWriteUtc = DateTime.FromFileTimeUtc(initialSnapshot.LastWriteTimeTicks);
                origLastAccessUtc = DateTime.FromFileTimeUtc(initialSnapshot.LastAccessTimeTicks);

                using var sha256 = options.HashAlgorithm == HashAlgorithmType.Sha256
                    ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
                    : null;
                var crc32 = options.HashAlgorithm == HashAlgorithmType.Crc32 ? new FastCrc32() : null;
                var xxh64 = options.HashAlgorithm == HashAlgorithmType.XxHash64 ? new FastXxHash64() : null;

                // 可选：智能测速探针（绕过 OS 页缓存直读物理介质，速度达标则完全不写入 SSD！）
                int probeCacheLen = 0;
                if (options.EnableSpeedProbe)
                {
                    item.Status = FileRefreshStatus.Probing;
                    item.Message = options.UseNoBufferingDirectRead ? "正在无缓冲直读测速..." : "正在测速...";

                    int probeTarget = (int)Math.Min(origLength, (long)Math.Clamp(options.ProbeSampleMB, 1, 64) * 1024 * 1024);
                    probeCache = ArrayPool<byte>.Shared.Rent(probeTarget);

                    var probeSw = Stopwatch.StartNew();
                    int totalProbeRead = 0;

                    Win32SafeFile.ReadDirectFromDisk(
                        targetPath,
                        BufferSize,
                        chunk =>
                        {
                            if (!pauseEvent.IsSet)
                            {
                                probeSw.Stop();
                                pauseEvent.Wait(ct);
                                probeSw.Start();
                            }
                            int toCopy = Math.Min(chunk.Length, probeTarget - totalProbeRead);
                            if (toCopy > 0)
                            {
                                chunk.Slice(0, toCopy).CopyTo(probeCache.AsSpan(totalProbeRead));
                                totalProbeRead += toCopy;
                            }
                            return totalProbeRead < probeTarget;
                        },
                        preferNoBuffering: options.UseNoBufferingDirectRead,
                        out bool probeUsedNoBuffering,
                        ct);

                    probeSw.Stop();
                    probeCacheLen = totalProbeRead;

                    double sec = Math.Max(probeSw.Elapsed.TotalSeconds, 0.001);
                    double probeMBps = (totalProbeRead / (1024.0 * 1024.0)) / sec;
                    item.ReadSpeedMBps = probeMBps;
                    if (item.BaselineReadSpeedMBps <= 0)
                        item.BaselineReadSpeedMBps = probeMBps;

                    if (totalProbeRead >= 1024 * 1024 && probeMBps >= options.SpeedThresholdMBps)
                    {
                        item.Status = FileRefreshStatus.SkippedFast;
                        string modeTag = probeUsedNoBuffering ? "直读" : "缓冲读";
                        item.Message = $"{modeTag}速度 {probeMBps:F0} MB/s >= {options.SpeedThresholdMBps:F0} MB/s，无需刷新";
                        log?.Invoke($"[测速达标跳过] {item.RelativePath} ({modeTag} {probeMBps:F0} MB/s)");
                        return item.Status;
                    }

                    // 已直读了开头 probeCacheLen 字节，直接推进 srcStream 位置避免重复读取
                    if (probeCacheLen > 0)
                        srcStream.Seek(probeCacheLen, SeekOrigin.Begin);
                }

                // 跨线程并发安全的磁盘剩余空间检查与预留（放在测速筛选之后，快速跳过文件不会误报空间不足）
                if (!TryReserveDiskSpace(targetPath, origLength, options.MinFreeSpaceMarginBytes, out reservedDrive, out long availableBytes))
                {
                    long required = origLength + options.MinFreeSpaceMarginBytes;
                    item.Status = FileRefreshStatus.SkippedNoSpace;
                    item.Message = $"磁盘空间不足（需要 {ColdFileItem.FormatBytes(required)}，可用 {ColdFileItem.FormatBytes(availableBytes)}）";
                    log?.Invoke($"[空间不足跳过] {targetPath}: {item.Message}");
                    return item.Status;
                }
                reservedBytes = origLength;

                // 阶段 1：写入同目录隐藏临时文件 .cdrtmp（超长文件名自动生成 .cdrmeta）
                string token = Guid.NewGuid().ToString("N")[..12];
                var sibling = RecoveryManager.BuildSiblingPaths(targetPath, token);
                tempPath = sibling.TempPath;
                backupPath = sibling.BackupPath;
                metaPath = sibling.MetaPath;

                if (metaPath is not null)
                {
                    RecoveryManager.WriteLongNameMetaFile(metaPath, Path.GetFileName(targetPath));
                }

                string extTemp = Win32SafeFile.ToExtendedPath(tempPath);

                item.Status = FileRefreshStatus.Refreshing;
                item.Message = "正在写入新副本...";

                var copySw = Stopwatch.StartNew();
                long totalCopied = 0;
                double maxBytesPerSec = options.MaxWriteSpeedMBps > 0
                    ? options.MaxWriteSpeedMBps * 1024.0 * 1024.0
                    : 0;

                using (var dstStream = new FileStream(
                    extTemp,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 4096,
                    FileOptions.SequentialScan))
                {
                    try { File.SetAttributes(extTemp, FileAttributes.Hidden | FileAttributes.Temporary); } catch { }

                    // 预分配连续簇，降低 NTFS 碎片并提升顺序写性能
                    if (origLength > 0)
                        dstStream.SetLength(origLength);

                    if (probeCache is not null)
                    {
                        if (probeCacheLen > 0)
                        {
                            dstStream.Write(probeCache, 0, probeCacheLen);
                            UpdateHash(sha256, crc32, xxh64, probeCache.AsSpan(0, probeCacheLen));
                            totalCopied += probeCacheLen;
                            onBytesProgress?.Invoke(probeCacheLen, origLength > 0 ? totalCopied * 100.0 / origLength : 100.0, item.ReadSpeedMBps);
                            ThrottleIfNeeded(totalCopied, maxBytesPerSec, copySw, pauseEvent, ct);
                        }
                        ArrayPool<byte>.Shared.Return(probeCache);
                        probeCache = null;
                    }

                    // 双缓冲 Ping-Pong 流水线：写入当前块到盘与后台只读算源哈希并行，下一轮读入另一块独立缓冲，严格保序且零竞争
                    byte[] activeBuf = bufferA;
                    byte[] standbyBuf = bufferB;
                    int maxChunk = Math.Min(BufferSize, Math.Min(bufferA.Length, bufferB.Length));

                    try
                    {
                        int read;
                        while ((read = srcStream.Read(activeBuf, 0, maxChunk)) > 0)
                        {
                            if (!pauseEvent.IsSet)
                            {
                                copySw.Stop();
                                pauseEvent.Wait(ct);
                                copySw.Start();
                            }
                            ct.ThrowIfCancellationRequested();

                            // 确保上一块源哈希已算完（严格保序 + 保证 standbyBuf 下一轮可安全覆写）
                            if (copyHashTask is not null)
                            {
                                copyHashTask.GetAwaiter().GetResult();
                                copyHashTask = null;
                            }

                            byte[] hashBuf = activeBuf;
                            int hashLen = read;
                            copyHashTask = Task.Run(() => UpdateHash(sha256, crc32, xxh64, hashBuf.AsSpan(0, hashLen)));

                            // 主线程同时只读 activeBuf 写入磁盘，与后台只读算哈希零竞争
                            dstStream.Write(activeBuf, 0, read);
                            totalCopied += read;

                            ThrottleIfNeeded(totalCopied, maxBytesPerSec, copySw, pauseEvent, ct);

                            double sec = Math.Max(copySw.Elapsed.TotalSeconds, 0.001);
                            double speed = (totalCopied / (1024.0 * 1024.0)) / sec;
                            onBytesProgress?.Invoke(read, origLength > 0 ? totalCopied * 100.0 / origLength : 100.0, speed);

                            (activeBuf, standbyBuf) = (standbyBuf, activeBuf);
                        }

                        // 合流等待最后一块源哈希彻底完成（并传播任何异常）
                        if (copyHashTask is not null)
                        {
                            copyHashTask.GetAwaiter().GetResult();
                            copyHashTask = null;
                        }
                    }
                    finally
                    {
                        // 安全铁律：必须在 sha256 Dispose 及 ArrayPool Return 之前确保后台哈希任务 100% 退出！
                        if (copyHashTask is not null)
                        {
                            try { copyHashTask.GetAwaiter().GetResult(); } catch { }
                            copyHashTask = null;
                        }
                    }

                    // 强制刷入物理硬盘（FlushFileBuffers），确保所有数据离开页缓存落盘到 SSD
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

                sourceHash = FinalizeHash(sha256, crc32, xxh64);

                // 阶段 2：在仍然持有源文件只读防写锁的前提下，绕过 OS 页缓存从物理 SSD 回读 .cdrtmp 完整校验！
                item.Status = FileRefreshStatus.Verifying;
                item.Message = options.UseNoBufferingDirectRead
                    ? $"正在 {options.HashAlgorithm} 无缓冲物理回读校验..."
                    : $"正在 {options.HashAlgorithm} 回读校验...";

                (string verifyHash, long verifiedBytes, verifiedDirect) = ComputeFileHashDirect(
                    tempPath,
                    options.HashAlgorithm,
                    options.UseNoBufferingDirectRead,
                    pauseEvent,
                    ct);

                if (verifiedBytes != origLength)
                {
                    throw new InvalidDataException($"回读校验字节数异常！预期 {origLength}，实读 {verifiedBytes}，已中止替换以保护原文件！");
                }

                if (!string.Equals(sourceHash, verifyHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"数据校验失败！源哈希={sourceHash}，物理回读哈希={verifyHash}，已中止替换以保护原文件！");
                }

                // 阶段 3：在释放源句柄前，将过滤后的合法属性与目标时间戳设置好到 .cdrtmp 上，把替换窗口压缩至微秒级
                finalLastWriteUtc = options.PostTimestampMode switch
                {
                    PostRefreshTimestampMode.SetToNow => DateTime.UtcNow,
                    PostRefreshTimestampMode.CustomTime => options.CustomPostLocalTime.ToUniversalTime(),
                    _ => origLastWriteUtc
                };
                finalCreationUtc = (options.PostTimestampMode == PostRefreshTimestampMode.CustomTime && options.CustomTimeAlsoUpdatesCreation)
                    ? options.CustomPostLocalTime.ToUniversalTime()
                    : origCreationUtc;

                FileAttributes cleanAttrs = origAttrs & SettableAttributesMask;
                try { File.SetAttributes(extTemp, cleanAttrs == 0 ? FileAttributes.Normal : cleanAttrs); } catch { }
                try
                {
                    File.SetCreationTimeUtc(extTemp, finalCreationUtc);
                    File.SetLastWriteTimeUtc(extTemp, finalLastWriteUtc);
                    File.SetLastAccessTimeUtc(extTemp, origLastAccessUtc);
                }
                catch { }

                // 释放源句柄前最后一次核对内核级快照（包含 ChangeTime，防止任何并发元数据或内容修改）
                if (!Win32SafeFile.TryGetFileSafetySnapshot(srcStream.SafeFileHandle, out var preSwapSnapshot) ||
                    preSwapSnapshot.FileSize != initialSnapshot.FileSize ||
                    preSwapSnapshot.LastWriteTimeTicks != initialSnapshot.LastWriteTimeTicks ||
                    preSwapSnapshot.ChangeTimeTicks != initialSnapshot.ChangeTimeTicks)
                {
                    item.Status = FileRefreshStatus.SkippedLockedOrSystem;
                    item.Message = "源文件在刷新/校验期间发生变更，已放弃替换以防覆盖新数据";
                    log?.Invoke($"[并发修改跳过] {item.RelativePath}");
                    SafeDeleteFile(tempPath, log);
                    SafeDeleteFile(metaPath, log);
                    tempPath = null;
                    metaPath = null;
                    return item.Status;
                }
            } // <--- 此处释放 srcStream，紧接着立即执行原子替换，无锁窗口仅微秒级！

            // 若用户允许刷新只读文件，ReplaceFileW 前临时移除只读属性
            if ((origAttrs & FileAttributes.ReadOnly) != 0)
            {
                FileAttributes withoutRo = origAttrs & SettableAttributesMask;
                File.SetAttributes(extTarget, withoutRo == 0 ? FileAttributes.Normal : withoutRo);
                clearedReadOnly = true;
            }

            // 阶段 4：Win32 ReplaceFileW 内核级原子替换（生成 .cdrbak 备份；遇杀软短暂占用时先复核源文件未变再退避重试）
            item.Status = FileRefreshStatus.Swapping;
            item.Message = "正在原子替换...";
            AtomicReplaceWithSafeRetry(targetPath, tempPath!, backupPath!, initialSnapshot, effectiveIgnoreAcl, log);
            tempPath = null; // 临时文件已原子成为目标文件

            // 事后兜底防线（Fail-Closed）：删除 .cdrbak 前必须成功核验其大小与修改时间与原快照完全一致！
            if (!TryGetSnapshotWithRetry(backupPath!, out var bakSnapshot))
            {
                item.Status = FileRefreshStatus.Failed;
                item.Message = $"无法核验备份快照，为防竞态丢数据已保留备份：{Path.GetFileName(backupPath)}";
                log?.Invoke($"[安全保留备份] {item.RelativePath} 无法读取备份快照 {backupPath}，已严禁删除并保留备份！");
                backupPath = null;
                metaPath = null;
                return item.Status;
            }

            if (bakSnapshot.FileSize != initialSnapshot.FileSize ||
                bakSnapshot.LastWriteTimeTicks != initialSnapshot.LastWriteTimeTicks)
            {
                item.Status = FileRefreshStatus.Failed;
                item.Message = $"检测到微秒级并发修改！已保留原文件备份以防数据丢失：{Path.GetFileName(backupPath)}";
                log?.Invoke($"[高危竞态拦截] {item.RelativePath} 的备份 {backupPath} 与初始快照不一致，已严禁删除并保留备份！");
                backupPath = null;
                metaPath = null;
                return item.Status;
            }

            // 确保最终文件时间戳与用户设定一致，并对新目标文件补做一次 FlushFileBuffers
            try
            {
                File.SetCreationTimeUtc(extTarget, finalCreationUtc);
                File.SetLastWriteTimeUtc(extTarget, finalLastWriteUtc);
                File.SetLastAccessTimeUtc(extTarget, origLastAccessUtc);
            }
            catch { }

            Win32SafeFile.TryFlushFileToDisk(targetPath);

            // 删除 .cdrbak 前最终确认新目标文件真实存在且长度完全匹配
            if (!File.Exists(extTarget) || new FileInfo(extTarget).Length != origLength)
            {
                item.Status = FileRefreshStatus.Failed;
                item.Message = $"替换后目标文件核验异常，已保留备份防止数据丢失：{Path.GetFileName(backupPath)}";
                log?.Invoke($"[高危保留备份] {item.RelativePath} 替换后目标文件异常，已严禁删除备份：{backupPath}");
                backupPath = null;
                metaPath = null;
                return item.Status;
            }

            if (clearedReadOnly)
            {
                try
                {
                    FileAttributes restoreAttrs = origAttrs & (SettableAttributesMask | FileAttributes.ReadOnly);
                    File.SetAttributes(extTarget, restoreAttrs == 0 ? FileAttributes.Normal : restoreAttrs);
                }
                catch { }
                clearedReadOnly = false;
            }

            // 确认 100% 安全后，带退避重试删除已完成使命的 .cdrbak 与 .cdrmeta
            SafeDeleteFile(backupPath, log);
            SafeDeleteFile(metaPath, log);
            backupPath = null;
            metaPath = null;

            // 阶段 5：记录断点进度（独立容错，不因进度库写入失败而将已成功替换的文件误标为失败）
            try
            {
                _progressStore.RecordCompleted(targetPath, origLength, origLastWriteUtc, finalLastWriteUtc, sourceHash);
            }
            catch (Exception recEx)
            {
                log?.Invoke($"[断点记录警告] {item.RelativePath} 已刷新成功，但写入进度库失败：{recEx.Message}");
            }

            item.DisplayTime = options.FilterTimeField == TimeFieldType.LastWriteTime
                ? finalLastWriteUtc.ToLocalTime()
                : finalCreationUtc.ToLocalTime();
            item.Status = FileRefreshStatus.Completed;
            string verifyTag = verifiedDirect ? "物理直读校验" : "缓冲回读校验";
            item.Message = $"刷新成功 ({options.HashAlgorithm} {verifyTag}: {sourceHash[..Math.Min(8, sourceHash.Length)]})";
            log?.Invoke($"[刷新成功] {item.RelativePath} | {item.SizeText} | 写 {item.WriteSpeedMBps:F0} MB/s | {verifyTag}通过");
            return item.Status;
        }
        catch (OperationCanceledException)
        {
            SafeDeleteFile(tempPath, log);
            if (backupPath is null || !File.Exists(Win32SafeFile.ToExtendedPath(backupPath)))
                SafeDeleteFile(metaPath, log);
            RestoreReadOnlyIfNeeded(clearedReadOnly, extTarget, origAttrs);
            item.Status = FileRefreshStatus.Pending;
            item.Message = "已安全中止（原文件未受影响）";
            throw;
        }
        catch (Exception ex)
        {
            SafeDeleteFile(tempPath, log);
            if (backupPath is null || !File.Exists(Win32SafeFile.ToExtendedPath(backupPath)))
                SafeDeleteFile(metaPath, log);
            RestoreReadOnlyIfNeeded(clearedReadOnly, extTarget, origAttrs);
            item.Status = FileRefreshStatus.Failed;
            item.Message = ex.Message;
            log?.Invoke($"[刷新失败] {item.RelativePath}: {ex.Message}");
            return item.Status;
        }
        finally
        {
            // 安全铁律：必须先等待后台哈希任务 100% 退出，才允许归还 ArrayPool 缓冲！
            if (copyHashTask is not null)
            {
                try { copyHashTask.GetAwaiter().GetResult(); } catch { }
            }
            ReleaseDiskSpace(reservedDrive, reservedBytes);
            if (probeCache is not null)
                ArrayPool<byte>.Shared.Return(probeCache);
            ArrayPool<byte>.Shared.Return(bufferA);
            ArrayPool<byte>.Shared.Return(bufferB);
        }
    }

    private static void AtomicReplaceWithSafeRetry(
        string targetPath,
        string tempPath,
        string backupPath,
        FileSafetySnapshot initialSnapshot,
        bool ignoreAclAndMergeErrors,
        Action<string>? log)
    {
        int[] retryDelaysMs = [100, 200, 350];
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Win32SafeFile.AtomicReplace(targetPath, tempPath, backupPath, ignoreAclAndMergeErrors);
                return;
            }
            catch (Win32Exception ex) when (attempt < retryDelaysMs.Length &&
                                            (ex.NativeErrorCode == 32 || ex.NativeErrorCode == 33 || ex.NativeErrorCode == 1175))
            {
                // 遇杀毒软件/索引器短暂占用时短暂等待，重试前强制复核源文件未被外部修改！
                Thread.Sleep(retryDelaysMs[attempt]);
                if (!Win32SafeFile.TryGetFileSafetySnapshot(targetPath, out var checkSnap) ||
                    checkSnap.FileSize != initialSnapshot.FileSize ||
                    checkSnap.LastWriteTimeTicks != initialSnapshot.LastWriteTimeTicks)
                {
                    throw new IOException("重试原子替换前检测到源文件已被外部修改，已中止替换以保护新数据！");
                }
                log?.Invoke($"[替换重试] {Path.GetFileName(targetPath)} 短暂被占用 (Win32 Error {ex.NativeErrorCode})，第 {attempt + 1} 次安全重试...");
            }
        }
    }

    private static bool TryGetSnapshotWithRetry(string path, out FileSafetySnapshot snapshot)
    {
        for (int i = 0; i < 3; i++)
        {
            if (Win32SafeFile.TryGetFileSafetySnapshot(path, out snapshot))
                return true;
            Thread.Sleep(50);
        }
        snapshot = default;
        return false;
    }

    private static void RestoreReadOnlyIfNeeded(bool clearedReadOnly, string extTarget, FileAttributes origAttrs)
    {
        if (!clearedReadOnly || !File.Exists(extTarget)) return;
        try
        {
            FileAttributes restoreAttrs = origAttrs & (SettableAttributesMask | FileAttributes.ReadOnly);
            File.SetAttributes(extTarget, restoreAttrs == 0 ? FileAttributes.Normal : restoreAttrs);
        }
        catch { }
    }

    private bool TryReserveDiskSpace(
        string filePath,
        long fileSize,
        long marginBytes,
        out string? driveKey,
        out long availableAfterReserved)
    {
        driveKey = null;
        availableAfterReserved = 0;

        string? root = Path.GetPathRoot(Path.GetFullPath(filePath));
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            return true;

        lock (_spaceLock)
        {
            var drive = new DriveInfo(root);
            long alreadyReserved = _reservedBytesByDrive.TryGetValue(root, out long r) ? r : 0;
            availableAfterReserved = Math.Max(0, drive.AvailableFreeSpace - alreadyReserved);
            long required = fileSize + marginBytes;
            if (availableAfterReserved < required)
                return false;

            _reservedBytesByDrive[root] = alreadyReserved + fileSize;
            driveKey = root;
            return true;
        }
    }

    private void ReleaseDiskSpace(string? driveKey, long bytes)
    {
        if (string.IsNullOrEmpty(driveKey) || bytes <= 0) return;
        lock (_spaceLock)
        {
            if (_reservedBytesByDrive.TryGetValue(driveKey, out long current))
            {
                long next = Math.Max(0, current - bytes);
                if (next == 0) _reservedBytesByDrive.Remove(driveKey);
                else _reservedBytesByDrive[driveKey] = next;
            }
        }
    }

    private static void ThrottleIfNeeded(
        long totalBytesWritten,
        double maxBytesPerSec,
        Stopwatch sw,
        ManualResetEventSlim pauseEvent,
        CancellationToken ct)
    {
        if (maxBytesPerSec <= 0) return;

        double targetElapsedMs = (totalBytesWritten / maxBytesPerSec) * 1000.0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!pauseEvent.IsSet)
            {
                sw.Stop();
                pauseEvent.Wait(ct);
                sw.Start();
            }

            double delayMs = targetElapsedMs - sw.Elapsed.TotalMilliseconds;
            if (delayMs <= 2.0) break;

            int sleepMs = (int)Math.Min(delayMs, 100.0);
            if (sleepMs > 0) Thread.Sleep(sleepMs);
        }
    }

    private static unsafe (string Hash, long BytesRead, bool UsedNoBuffering) ComputeFileHashDirect(
        string filePath,
        HashAlgorithmType algo,
        bool preferNoBuffering,
        ManualResetEventSlim pauseEvent,
        CancellationToken ct)
    {
        using var sha256 = algo == HashAlgorithmType.Sha256 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        var crc32 = algo == HashAlgorithmType.Crc32 ? new FastCrc32() : null;
        var xxh64 = algo == HashAlgorithmType.XxHash64 ? new FastXxHash64() : null;

        long bytesRead = Win32SafeFile.ReadDirectFromDiskPipelined(
            filePath,
            BufferSize,
            onUnmanagedChunk: (ptr, len) => UpdateHash(sha256, crc32, xxh64, new ReadOnlySpan<byte>((void*)ptr, len)),
            onManagedFallbackChunk: (buf, len) => UpdateHash(sha256, crc32, xxh64, buf.AsSpan(0, len)),
            preferNoBuffering: preferNoBuffering,
            usedNoBuffering: out bool usedNoBuffering,
            ct: ct,
            beforeNextRead: () => pauseEvent.Wait(ct));

        return (FinalizeHash(sha256, crc32, xxh64), bytesRead, usedNoBuffering);
    }

    private static void UpdateHash(IncrementalHash? sha256, FastCrc32? crc32, FastXxHash64? xxh64, ReadOnlySpan<byte> data)
    {
        if (sha256 is not null) sha256.AppendData(data);
        else if (crc32 is not null) crc32.Append(data);
        else xxh64!.Append(data);
    }

    private static string FinalizeHash(IncrementalHash? sha256, FastCrc32? crc32, FastXxHash64? xxh64)
    {
        if (sha256 is not null) return Convert.ToHexString(sha256.GetHashAndReset());
        if (crc32 is not null) return crc32.GetHexHashAndReset();
        return xxh64!.GetHexHashAndReset();
    }

    private static string StripExtendedPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
            return @"\\" + path.Substring(8);
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path.Substring(4);
        return path;
    }

    private static void SafeDeleteFile(string? path, Action<string>? log = null)
    {
        if (string.IsNullOrEmpty(path)) return;
        string ext = Win32SafeFile.ToExtendedPath(path);
        int[] delays = [50, 100, 200, 300, 500];

        for (int attempt = 0; attempt <= delays.Length; attempt++)
        {
            try
            {
                if (!File.Exists(ext)) return;
                var attrs = File.GetAttributes(ext);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(ext, attrs & ~FileAttributes.ReadOnly);
                File.Delete(ext);
                return;
            }
            catch (Exception ex) when (attempt < delays.Length && (ex is IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(delays[attempt]);
            }
            catch (Exception ex)
            {
                log?.Invoke($"[清理警告] 未能立即删除临时/备份文件（可稍后点击“恢复/清理”）：{path} ({ex.Message})");
                return;
            }
        }
    }
}
