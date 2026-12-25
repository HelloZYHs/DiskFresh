using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ColdDataRefresher.Core;
using Microsoft.Win32;

namespace ColdDataRefresher;

public partial class MainWindow : Window
{
    private readonly ProgressStore _progressStore;
    private readonly ColdDataEngine _engine;
    private ObservableCollection<ColdFileItem> _files = [];
    private readonly ManualResetEventSlim _pauseEvent = new(true);

    private CancellationTokenSource? _cts;
    private Task? _activeTask;
    private string? _lastScannedDirectory;
    private List<string>? _lastScanArtifacts;
    private bool _isBusy;
    private bool _isPaused;
    private bool _isClosingGracefully;

    public MainWindow()
    {
        InitializeComponent();
        _progressStore = new ProgressStore();
        _engine = new ColdDataEngine(_progressStore);

        DgFiles.ItemsSource = _files;
        DpCutoffDate.SelectedDate = DateTime.Today.AddDays(-300);
        DpCustomPostDate.SelectedDate = DateTime.Today;
        TxtCustomPostTime.Text = DateTime.Now.ToString("HH:mm:ss");

        UpdateAdminBadge();
        AppendLog($"程序已启动。断点进度库：{_progressStore.StorePath}（已记录 {_progressStore.Count} 条）");
    }

    private void UpdateAdminBadge()
    {
        bool isAdmin = Win32SafeFile.IsRunningAsAdministrator();
        if (isAdmin)
        {
            TxtAdminStatus.Text = "管理员权限";
            TxtAdminStatus.Foreground = new SolidColorBrush(Color.FromRgb(22, 101, 52));
            BadgeAdmin.Background = new SolidColorBrush(Color.FromRgb(220, 252, 231));
            BadgeAdmin.BorderBrush = new SolidColorBrush(Color.FromRgb(134, 239, 172));
            BtnRestartAdmin.Visibility = Visibility.Collapsed;
        }
        else
        {
            TxtAdminStatus.Text = "标准权限";
        }
    }

    private static string? NormalizeDir(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            string trimmed = raw.Trim().Trim('"');
            return Path.GetFullPath(trimmed).TrimEnd('\\', '/');
        }
        catch
        {
            return null;
        }
    }

    private bool IsCurrentDirMatchingLastScan()
    {
        if (_lastScannedDirectory is null || _files.Count == 0) return false;
        string? cur = NormalizeDir(TxtTargetDir.Text);
        return cur is not null && string.Equals(cur, _lastScannedDirectory, StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateDriveInfoBadge(string rawPath)
    {
        string dir = rawPath.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(Win32SafeFile.ToExtendedPath(dir)))
        {
            TxtDriveInfo.Text = "未选择有效目录";
            TxtDriveInfo.Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105));
            BadgeDriveInfo.Background = new SolidColorBrush(Color.FromRgb(241, 245, 249));
            BadgeDriveInfo.BorderBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225));
            BadgeDriveInfo.ToolTip = "自动检测目标卷的文件系统与介质类型（SSD/HDD/网络路径）";
            return;
        }

        var info = Win32SafeFile.InspectVolume(dir);
        TxtDriveInfo.Text = info.SummaryText;
        BadgeDriveInfo.ToolTip = info.HasSafetyWarning ? info.WarningMessage : $"目标卷 {info.RootPath}：{info.SummaryText}（适合安全刷新）";

        if (info.HasSafetyWarning)
        {
            TxtDriveInfo.Foreground = new SolidColorBrush(Color.FromRgb(153, 27, 27));
            BadgeDriveInfo.Background = new SolidColorBrush(Color.FromRgb(254, 226, 226));
            BadgeDriveInfo.BorderBrush = new SolidColorBrush(Color.FromRgb(252, 165, 165));
        }
        else
        {
            TxtDriveInfo.Foreground = new SolidColorBrush(Color.FromRgb(22, 101, 52));
            BadgeDriveInfo.Background = new SolidColorBrush(Color.FromRgb(220, 252, 231));
            BadgeDriveInfo.BorderBrush = new SolidColorBrush(Color.FromRgb(134, 239, 172));
        }
    }

    private void TxtTargetDir_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateDriveInfoBadge(TxtTargetDir.Text);

        // 安全防线：若目标目录被修改且与上次扫描目录不一致，禁止直接刷新/测速，防止卷锁和扫描列表错位
        if (!_isBusy && _files.Count > 0)
        {
            bool match = IsCurrentDirMatchingLastScan();
            BtnStart.IsEnabled = match && _files.Any(x => x.Status == FileRefreshStatus.Pending);
            BtnBenchmark.IsEnabled = match;
            if (!match)
            {
                TxtStatusHeadline.Text = "目标目录已变更，请先点击“1. 扫描冷数据”以刷新文件列表";
            }
        }
    }

    private void BtnBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择需要扫描和刷新冷数据的目录"
        };
        if (Directory.Exists(TxtTargetDir.Text))
            dialog.InitialDirectory = TxtTargetDir.Text;

        if (dialog.ShowDialog() == true)
        {
            TxtTargetDir.Text = dialog.FolderName;
            UpdateDriveInfoBadge(dialog.FolderName);
        }
    }

    private void BtnRestartAdmin_Click(object sender, RoutedEventArgs e)
    {
        if (Win32SafeFile.RestartAsAdministrator())
        {
            Application.Current.Shutdown();
        }
    }

    private void CmbTimeFilterMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        PanelColdDays.Visibility = CmbTimeFilterMode.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        PanelCutoffDate.Visibility = CmbTimeFilterMode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CmbPostTimeMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        bool isCustom = CmbPostTimeMode.SelectedIndex == 2;
        PanelCustomPostTime.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
        ChkCustomCreation.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BtnSetPostNow_Click(object sender, RoutedEventArgs e)
    {
        DpCustomPostDate.SelectedDate = DateTime.Today;
        TxtCustomPostTime.Text = DateTime.Now.ToString("HH:mm:ss");
    }

    private bool TryBuildOptions(out RefreshOptions options)
    {
        options = new RefreshOptions();

        string dir = TxtTargetDir.Text.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(Win32SafeFile.ToExtendedPath(dir)))
        {
            MessageBox.Show("请先选择有效的目标目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (!int.TryParse(TxtColdDays.Text.Trim(), out int coldDays) || coldDays < 0)
        {
            MessageBox.Show("冷数据天数必须为非负整数。", "参数错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (!double.TryParse(TxtMinSizeMB.Text.Trim(), out double minSizeMB) || minSizeMB < 0)
        {
            MessageBox.Show("最小文件体积必须为非负数字。", "参数错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (!double.TryParse(TxtSpeedThreshold.Text.Trim(), out double speedThreshold) || speedThreshold <= 0)
        {
            MessageBox.Show("测速阈值必须为大于 0 的数字。", "参数错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (!int.TryParse(TxtProbeMB.Text.Trim(), out int probeMB) || probeMB < 1 || probeMB > 64)
        {
            MessageBox.Show("采样大小需在 1 ~ 64 MB 之间。", "参数错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (!double.TryParse(TxtMaxWriteSpeed.Text.Trim(), out double maxWriteMBps) || maxWriteMBps < 0)
        {
            MessageBox.Show("写入限速必须为非负数字（0 表示不限速）。", "参数错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (!double.TryParse(TxtCooldownGB.Text.Trim(), out double cooldownGB) || cooldownGB < 0)
        {
            MessageBox.Show("温控冷却阈值（GB）必须为非负数字（0 表示不启用）。", "参数错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (!int.TryParse(TxtCooldownSec.Text.Trim(), out int cooldownSec) || cooldownSec < 1 || cooldownSec > 600)
        {
            MessageBox.Show("冷却暂停时间需在 1 ~ 600 秒之间。", "参数错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (!TryCombineDateAndTime(DpCutoffDate.SelectedDate ?? DateTime.Today, TxtCutoffTime.Text.Trim(), out DateTime cutoffLocal))
        {
            MessageBox.Show("截止时间格式无效，请使用 HH:mm:ss（例如 00:00:00）。", "参数错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (!TryCombineDateAndTime(DpCustomPostDate.SelectedDate ?? DateTime.Today, TxtCustomPostTime.Text.Trim(), out DateTime customPostLocal))
        {
            MessageBox.Show("手动指定的刷新后时间格式无效，请使用 HH:mm:ss（例如 12:00:00）。", "参数错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        options.TargetDirectory = dir;
        options.TimeFilterMode = (TimeFilterMode)CmbTimeFilterMode.SelectedIndex;
        options.FilterTimeField = (TimeFieldType)CmbTimeField.SelectedIndex;
        options.ColdDays = coldDays;
        options.CutoffLocalTime = cutoffLocal;
        options.MinFileSizeMB = minSizeMB;

        options.EnableSpeedProbe = ChkSpeedProbe.IsChecked == true;
        options.SpeedThresholdMBps = speedThreshold;
        options.ProbeSampleMB = probeMB;

        options.HashAlgorithm = (HashAlgorithmType)CmbHashAlgo.SelectedIndex;
        options.UseNoBufferingDirectRead = ChkDirectRead.IsChecked == true;
        options.MaxConcurrency = CmbConcurrency.SelectedIndex + 1;
        options.MaxWriteSpeedMBps = maxWriteMBps;
        options.CooldownAfterGB = cooldownGB;
        options.CooldownSeconds = cooldownSec;

        options.PostTimestampMode = (PostRefreshTimestampMode)CmbPostTimeMode.SelectedIndex;
        options.CustomPostLocalTime = customPostLocal;
        options.CustomTimeAlsoUpdatesCreation = ChkCustomCreation.IsChecked == true;

        options.SkipAlreadyRefreshed = ChkSkipAlreadyDone.IsChecked == true;
        options.SkipReadOnly = ChkSkipReadOnly.IsChecked == true;
        options.SkipCompressed = ChkSkipCompressed.IsChecked == true;
        options.SkipSystemAndHidden = ChkSkipSysHidden.IsChecked == true;
        options.ExcludeCommonSystemDirs = ChkExcludeSysDirs.IsChecked == true;

        return true;
    }

    private static bool TryCombineDateAndTime(DateTime date, string timeText, out DateTime result)
    {
        if (TimeSpan.TryParse(timeText, out TimeSpan ts) && ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1))
        {
            result = DateTime.SpecifyKind(date.Date.Add(ts), DateTimeKind.Local);
            return true;
        }
        result = default;
        return false;
    }

    private async void BtnScan_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (!TryBuildOptions(out var options)) return;

        UpdateDriveInfoBadge(options.TargetDirectory);
        SetBusyState(true, isScanning: true);
        _files = [];
        DgFiles.ItemsSource = _files;
        _lastScannedDirectory = null;
        _lastScanArtifacts = null;
        PbOverall.IsIndeterminate = true;
        TxtStatusHeadline.Text = "正在高速扫描目录...";
        AppendLog($"开始扫描：{options.TargetDirectory}");

        _cts = new CancellationTokenSource();
        var detectedArtifacts = new List<string>();
        try
        {
            var scanTask = _engine.ScanAsync(
                options,
                onScanProgress: (scanned, matchedBytes, dir) =>
                {
                    Dispatcher.InvokeAsync(() =>
                    {
                        TxtCurrentFile.Text = $"已遍历 {scanned} 个文件 | 匹配总计 {ColdFileItem.FormatBytes(matchedBytes)} | {dir}";
                    });
                },
                log: AppendLog,
                ct: _cts.Token,
                detectedArtifacts: detectedArtifacts);

            _activeTask = scanTask;
            var found = await scanTask;

            // 一次性批量替换 ObservableCollection，万级/十万级文件瞬间渲染零卡顿
            _files = new ObservableCollection<ColdFileItem>(found);
            DgFiles.ItemsSource = _files;
            _lastScannedDirectory = NormalizeDir(options.TargetDirectory);
            _lastScanArtifacts = detectedArtifacts;

            int pendingCount = found.Count(x => x.IsSelected && x.Status == FileRefreshStatus.Pending);
            long pendingBytes = found.Where(x => x.IsSelected && x.Status == FileRefreshStatus.Pending).Sum(x => x.SizeBytes);

            string artifactHint = detectedArtifacts.Count > 0
                ? $"（另检测到 {detectedArtifacts.Count} 个残留临时/备份文件，刷新前将自动精准处理）"
                : string.Empty;

            TxtListSummary.Text = $"共 {found.Count} 个文件，待刷新 {pendingCount} 个（{ColdFileItem.FormatBytes(pendingBytes)}）";
            TxtStatusHeadline.Text = $"扫描完成：发现 {pendingCount} 个待刷新冷数据文件（{ColdFileItem.FormatBytes(pendingBytes)}）{artifactHint}";
            TxtStatsSummary.Text = $"待刷新: {pendingCount} | 完成: 0 | 跳过: {found.Count - pendingCount} | 失败: 0";
            AppendLog($"扫描完成：匹配 {found.Count} 个文件，其中待刷新 {pendingCount} 个（{ColdFileItem.FormatBytes(pendingBytes)}）{artifactHint}。");
        }
        catch (OperationCanceledException)
        {
            TxtStatusHeadline.Text = "扫描已取消";
            AppendLog("扫描被用户取消。");
        }
        catch (Exception ex)
        {
            TxtStatusHeadline.Text = "扫描出错";
            AppendLog($"[错误] 扫描失败：{ex.Message}");
            MessageBox.Show($"扫描失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _activeTask = null;
            PbOverall.IsIndeterminate = false;
            PbOverall.Value = 0;
            SetBusyState(false, isScanning: false);
        }
    }

    private async void BtnBenchmark_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (!TryBuildOptions(out var options)) return;

        if (!IsCurrentDirMatchingLastScan())
        {
            MessageBox.Show("目标目录已变更，请先重新点击“1. 扫描冷数据”。", "目录不一致", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        int selectedCount = _files.Count(x => x.IsSelected);
        if (selectedCount == 0)
        {
            MessageBox.Show("请先勾选需要测速的文件（可点击“全选待刷新”或“全选已完成(复测)”）。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        bool fullFileRead = CmbBenchmarkScope.SelectedIndex == 1;
        string modeDesc = fullFileRead ? "全文件物理直读" : $"采样前 {options.ProbeSampleMB} MB";

        SetBusyState(true, isScanning: false);
        _pauseEvent.Set();
        _isPaused = false;
        BtnPause.Content = "暂停";

        _cts = new CancellationTokenSource();
        TxtStatusHeadline.Text = $"[只读模式·零写入] 正在对 {selectedCount} 个文件进行 {modeDesc} 测速...";

        try
        {
            var benchTask = _engine.ReadOnlyBenchmarkAsync(
                _files,
                options,
                fullFileRead,
                _pauseEvent,
                onProgress: snap =>
                {
                    Dispatcher.InvokeAsync(() =>
                    {
                        double pct = snap.TotalBytes > 0
                            ? snap.ProcessedBytes * 100.0 / snap.TotalBytes
                            : (snap.TotalFiles > 0 ? snap.ProcessedFiles * 100.0 / snap.TotalFiles : 0);
                        PbOverall.Value = Math.Clamp(pct, 0, 100);
                        TxtStatsSummary.Text = $"只读测速: {snap.ProcessedFiles}/{snap.TotalFiles} | 已测: {snap.CompletedFiles} | 低速: {snap.SkippedFiles} | 读错: {snap.FailedFiles}";
                        TxtCurrentFile.Text = $"当前文件：{snap.CurrentFileName} ({snap.CurrentFilePercent:F1}%)";
                        string etaText = snap.EstimatedRemaining.HasValue ? snap.EstimatedRemaining.Value.ToString(@"hh\:mm\:ss") : "-";
                        TxtSpeedEta.Text = $"直读速度: {snap.InstantSpeedMBps:F1} MB/s | 已用: {snap.Elapsed:hh\\:mm\\:ss} | 预计剩余: {etaText}";
                    });
                },
                log: AppendLog,
                ct: _cts.Token);

            _activeTask = benchTask;
            var summary = await benchTask;

            string compareText = string.Empty;
            if (summary.ComparedFiles > 0)
            {
                double ratio = summary.AvgAfterSpeedMBps / Math.Max(summary.AvgBeforeSpeedMBps, 0.1);
                compareText = $" | 刷新前后对比({summary.ComparedFiles}个): 均速 {summary.AvgBeforeSpeedMBps:F0} → {summary.AvgAfterSpeedMBps:F0} MB/s ({ratio:F2}x)";
            }

            string headline = $"只读测速完成（零写入）：已测 {summary.TestedFiles} 个 | 均速 {summary.AverageSpeedMBps:F0} MB/s（最低 {summary.MinSpeedMBps:F0} / 最高 {summary.MaxSpeedMBps:F0}）| 低速 {summary.SlowFiles} 个 | 读错 {summary.ErrorFiles} 个{compareText}";
            TxtStatusHeadline.Text = headline;
            AppendLog($"[只读测速汇总] {headline} | 总读取 {ColdFileItem.FormatBytes(summary.TotalBytesRead)} | 物理直读 {summary.DirectReadFiles}/{summary.TestedFiles}");
        }
        catch (OperationCanceledException)
        {
            TxtStatusHeadline.Text = "只读测速已安全停止（零写入，文件列表状态未改变）";
            AppendLog("用户停止了只读测速。");
        }
        catch (Exception ex)
        {
            TxtStatusHeadline.Text = "只读测速出现异常";
            AppendLog($"[错误] 只读测速异常：{ex.Message}");
            if (!_isClosingGracefully)
                MessageBox.Show($"只读测速异常：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _activeTask = null;
            _pauseEvent.Set();
            _isPaused = false;
            SetBusyState(false, isScanning: false);
        }
    }

    private async void BtnStart_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (!TryBuildOptions(out var options)) return;

        // 安全防线：强校验扫描目录与当前目录一致，防止卷锁和介质检测错位
        if (!IsCurrentDirMatchingLastScan())
        {
            MessageBox.Show("目标目录与上次扫描目录不一致，请先重新点击“1. 扫描冷数据”。", "目录不一致", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        int pendingCount = _files.Count(x => x.IsSelected && x.Status == FileRefreshStatus.Pending);
        if (pendingCount == 0)
        {
            MessageBox.Show("当前没有处于“待刷新”且被勾选的文件，请先扫描冷数据。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // 启动前做存储介质与文件系统安全检查（HDD / 网络盘 / 非 NTFS 时弹窗二次确认）
        var volInfo = Win32SafeFile.InspectVolume(options.TargetDirectory);
        UpdateDriveInfoBadge(options.TargetDirectory);
        if (volInfo.HasSafetyWarning)
        {
            var confirm = MessageBox.Show(
                $"{volInfo.WarningMessage}\n\n确定仍要继续在该路径执行冷数据刷新吗？",
                "存储环境风险提示",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes)
                return;
        }

        SetBusyState(true, isScanning: false);
        _pauseEvent.Set();
        _isPaused = false;
        BtnPause.Content = "暂停";

        _cts = new CancellationTokenSource();
        TxtStatusHeadline.Text = $"正在安全刷新 {pendingCount} 个文件（已阻止系统自动休眠）...";
        AppendLog($"开始刷新 {pendingCount} 个文件 | 校验={options.HashAlgorithm} | 直读={options.UseNoBufferingDirectRead} | 并发={options.MaxConcurrency} | 限速={(options.MaxWriteSpeedMBps > 0 ? $"{options.MaxWriteSpeedMBps:F0}MB/s" : "不限")} | 时间策略={options.PostTimestampMode}");

        try
        {
            var preScanned = _lastScanArtifacts;
            var refreshTask = _engine.RefreshAsync(
                _files,
                options,
                _pauseEvent,
                onProgress: snap =>
                {
                    Dispatcher.InvokeAsync(() =>
                    {
                        double pct = snap.TotalBytes > 0
                            ? snap.ProcessedBytes * 100.0 / snap.TotalBytes
                            : (snap.TotalFiles > 0 ? snap.ProcessedFiles * 100.0 / snap.TotalFiles : 0);
                        PbOverall.Value = Math.Clamp(pct, 0, 100);
                        TxtStatsSummary.Text = $"进度: {snap.ProcessedFiles}/{snap.TotalFiles} | 完成: {snap.CompletedFiles} | 跳过: {snap.SkippedFiles} | 失败: {snap.FailedFiles}";
                        TxtCurrentFile.Text = $"当前文件：{snap.CurrentFileName} ({snap.CurrentFilePercent:F1}%)";
                        string etaText = snap.EstimatedRemaining.HasValue ? snap.EstimatedRemaining.Value.ToString(@"hh\:mm\:ss") : "-";
                        TxtSpeedEta.Text = $"速度: {snap.InstantSpeedMBps:F1} MB/s | 已用: {snap.Elapsed:hh\\:mm\\:ss} | 预计剩余: {etaText}";
                    });
                },
                log: AppendLog,
                ct: _cts.Token,
                preScannedArtifacts: preScanned);

            _activeTask = refreshTask;
            await refreshTask;

            // 若本次刷新有任何失败项，下次续跑时强制执行全目录自检（设为 null），否则保持空列表继续享受 0 秒启动
            bool hasFailures = _files.Any(x => x.Status == FileRefreshStatus.Failed);
            _lastScanArtifacts = hasFailures ? null : [];

            TxtStatusHeadline.Text = "冷数据刷新任务已完成！可点击“只读测速(零写入)”复测并对比刷新前后速度。";
            AppendLog("刷新任务全部完成。");
        }
        catch (OperationCanceledException)
        {
            _lastScanArtifacts = null; // 异常/中止后下次启动刷新重新做一次完整安全自检
            TxtStatusHeadline.Text = "已安全停止（所有已完成文件均已校验并保存断点，未完成文件未受损）";
            AppendLog("用户安全停止了刷新任务。");
        }
        catch (Exception ex)
        {
            _lastScanArtifacts = null;
            TxtStatusHeadline.Text = "刷新过程中出现异常";
            AppendLog($"[错误] 刷新异常：{ex.Message}");
            if (!_isClosingGracefully)
                MessageBox.Show($"刷新异常：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _activeTask = null;
            _pauseEvent.Set();
            _isPaused = false;
            SetBusyState(false, isScanning: false);
        }
    }

    private void BtnPause_Click(object sender, RoutedEventArgs e)
    {
        if (!_isBusy) return;
        if (_isPaused)
        {
            _pauseEvent.Set();
            _isPaused = false;
            BtnPause.Content = "暂停";
            TxtStatusHeadline.Text = "已继续运行...";
            AppendLog("任务已继续。");
        }
        else
        {
            _pauseEvent.Reset();
            _isPaused = true;
            BtnPause.Content = "继续";
            TxtStatusHeadline.Text = "已暂停";
            AppendLog("任务已暂停。");
        }
    }

    private void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        if (!_isBusy) return;
        _pauseEvent.Set();
        _cts?.Cancel();
        TxtStatusHeadline.Text = "正在安全停止，请稍候（等待当前原子步骤结束并清理临时文件）...";
    }

    private async void BtnRecover_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        string dir = TxtTargetDir.Text.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(Win32SafeFile.ToExtendedPath(dir)))
        {
            MessageBox.Show("请先选择需要扫描恢复的目标目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        bool excludeSysDirs = ChkExcludeSysDirs.IsChecked == true;
        SetBusyState(true, isScanning: true);
        PbOverall.IsIndeterminate = true;
        TxtStatusHeadline.Text = "正在扫描并校验恢复/清理残留临时文件...";
        _cts = new CancellationTokenSource();
        try
        {
            var recoverTask = Task.Run(() => RecoveryManager.RecoverAndClean(
                dir,
                AppendLog,
                _cts.Token,
                excludeCommonSystemDirs: excludeSysDirs,
                acquireVolumeLock: true));

            _activeTask = recoverTask;
            var report = await recoverTask;

            string summary =
                $"扫描完成：\n" +
                $"- 自动恢复缺失原文件的备份 (.cdrbak)：{report.RestoredBackups} 个\n" +
                $"- 安全保留可疑备份（原文件损坏/不一致或无法映射）：{report.PreservedSuspiciousBackups} 个\n" +
                $"- 经 SHA-256 逐字节核验一致后清理的旧备份 (.cdrbak)：{report.DeletedBackupFiles} 个\n" +
                $"- 清理未完成临时副本 (.cdrtmp)：{report.DeletedTempFiles} 个\n" +
                $"- 清理孤立元数据 (.cdrmeta)：{report.DeletedMetaFiles} 个\n" +
                $"- 失败：{report.Errors} 个";

            TxtStatusHeadline.Text = $"恢复/清理完成（恢复 {report.RestoredBackups}，保留可疑 {report.PreservedSuspiciousBackups}，清理 {report.DeletedTempFiles + report.DeletedBackupFiles}）";
            AppendLog(summary.Replace('\n', ' '));

            var icon = report.PreservedSuspiciousBackups > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information;
            MessageBox.Show(summary, "恢复/清理结果", MessageBoxButton.OK, icon);
        }
        catch (OperationCanceledException)
        {
            TxtStatusHeadline.Text = "恢复扫描已取消";
            AppendLog("恢复扫描被取消。");
        }
        catch (Exception ex)
        {
            TxtStatusHeadline.Text = "恢复/清理出错";
            AppendLog($"[错误] 恢复/清理失败：{ex.Message}");
            MessageBox.Show($"恢复/清理失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _activeTask = null;
            PbOverall.IsIndeterminate = false;
            SetBusyState(false, isScanning: false);
        }
    }

    private void BtnClearHistory_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var res = MessageBox.Show(
            $"确定要清除所有断点续传记录吗？（当前共 {_progressStore.Count} 条）\n清除后下次扫描将重新包含之前已刷新过的文件。",
            "确认清除", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (res == MessageBoxResult.Yes)
        {
            _progressStore.Clear();
            AppendLog("已清除全部断点续传记录。");
        }
    }

    private void BtnSelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var f in _files)
        {
            f.IsSelected = f.Status == FileRefreshStatus.Pending;
        }
    }

    private void BtnSelectSlow_Click(object sender, RoutedEventArgs e)
    {
        double threshold = double.TryParse(TxtSpeedThreshold.Text.Trim(), out double t) && t > 0 ? t : 150.0;
        int count = 0;
        foreach (var f in _files)
        {
            bool isSlowPending = f.Status == FileRefreshStatus.Pending &&
                                 f.BaselineReadSpeedMBps > 0 &&
                                 f.BaselineReadSpeedMBps < threshold;
            f.IsSelected = isSlowPending;
            if (isSlowPending) count++;
        }
        TxtStatusHeadline.Text = count > 0
            ? $"已筛选勾选 {count} 个低速待刷新文件（实测读速 < {threshold:F0} MB/s）"
            : $"未找到实测读速低于 {threshold:F0} MB/s 的待刷新文件（请先运行“只读测速(零写入)”）";
    }

    private void BtnSelectCompleted_Click(object sender, RoutedEventArgs e)
    {
        int count = 0;
        foreach (var f in _files)
        {
            bool isDone = f.Status == FileRefreshStatus.Completed;
            f.IsSelected = isDone;
            if (isDone) count++;
        }
        TxtStatusHeadline.Text = count > 0
            ? $"已勾选 {count} 个已刷新完成的文件，点击“只读测速(零写入)”即可复测对比提速效果"
            : "当前列表中尚无已刷新完成的文件";
    }

    private void BtnSelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var f in _files) f.IsSelected = false;
    }

    private void BtnClearLog_Click(object sender, RoutedEventArgs e)
    {
        TxtLog.Clear();
    }

    private void BtnExportLog_Click(object sender, RoutedEventArgs e)
    {
        var sfd = new SaveFileDialog
        {
            Title = "导出操作日志",
            Filter = "文本文件 (*.txt)|*.txt",
            FileName = $"ColdDataRefresher_Log_{DateTime.Now:yyyyMMdd_HHmmss}.txt"
        };
        if (sfd.ShowDialog() == true)
        {
            File.WriteAllText(sfd.FileName, TxtLog.Text, Encoding.UTF8);
            AppendLog($"日志已导出至：{sfd.FileName}");
        }
    }

    private void SetBusyState(bool busy, bool isScanning)
    {
        _isBusy = busy;
        bool dirMatches = IsCurrentDirMatchingLastScan();
        BtnScan.IsEnabled = !busy;
        BtnBrowse.IsEnabled = !busy;
        BtnRecover.IsEnabled = !busy;
        BtnClearHistory.IsEnabled = !busy;
        CmbBenchmarkScope.IsEnabled = !busy;
        BtnBenchmark.IsEnabled = !busy && dirMatches && _files.Count > 0;
        BtnStart.IsEnabled = !busy && dirMatches && _files.Any(x => x.Status == FileRefreshStatus.Pending);
        BtnPause.IsEnabled = busy && !isScanning;
        BtnStop.IsEnabled = busy;
    }

    private void AppendLog(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}";
        Dispatcher.InvokeAsync(() =>
        {
            TxtLog.AppendText(line);
            if (TxtLog.Text.Length > 200_000)
                TxtLog.Text = TxtLog.Text[^100_000..];
            TxtLog.ScrollToEnd();
        });
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isBusy) return;

        if (_isClosingGracefully)
        {
            e.Cancel = true;
            return;
        }

        var res = MessageBox.Show(
            "任务正在运行中。窗口将等待当前原子步骤结束并安全清理临时文件后再退出（不会丢失任何文件），确认退出吗？",
            "确认安全退出", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (res != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }

        e.Cancel = true;
        _isClosingGracefully = true;
        _pauseEvent.Set();
        _cts?.Cancel();
        TxtStatusHeadline.Text = "正在安全中止当前操作并清理临时文件，完成后自动退出...";
        BtnStop.IsEnabled = false;
        BtnPause.IsEnabled = false;

        try
        {
            if (_activeTask is not null)
            {
                await Task.WhenAny(_activeTask, Task.Delay(TimeSpan.FromSeconds(15)));
            }
        }
        catch { }

        _isBusy = false;
        Close();
    }
}
