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
    private readonly ObservableCollection<ColdFileItem> _files = [];
    private readonly ManualResetEventSlim _pauseEvent = new(true);

    private CancellationTokenSource? _cts;
    private bool _isBusy;
    private bool _isPaused;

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

    private void ChkSpeedProbe_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        bool enabled = ChkSpeedProbe.IsChecked == true;
        TxtSpeedThreshold.IsEnabled = enabled;
        TxtProbeMB.IsEnabled = enabled;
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
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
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
        options.MaxConcurrency = CmbConcurrency.SelectedIndex + 1;
        options.PostTimestampMode = (PostRefreshTimestampMode)CmbPostTimeMode.SelectedIndex;
        options.CustomPostLocalTime = customPostLocal;
        options.CustomTimeAlsoUpdatesCreation = ChkCustomCreation.IsChecked == true;

        options.SkipAlreadyRefreshed = ChkSkipAlreadyDone.IsChecked == true;
        options.SkipSystemAndHidden = ChkSkipSysHidden.IsChecked == true;
        options.ExcludeCommonSystemDirs = ChkExcludeSysDirs.IsChecked == true;

        return true;
    }

    private static bool TryCombineDateAndTime(DateTime date, string timeText, out DateTime result)
    {
        if (TimeSpan.TryParse(timeText, out TimeSpan ts) && ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1))
        {
            result = date.Date.Add(ts);
            return true;
        }
        result = default;
        return false;
    }

    private async void BtnScan_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (!TryBuildOptions(out var options)) return;

        SetBusyState(true, isScanning: true);
        _files.Clear();
        PbOverall.IsIndeterminate = true;
        TxtStatusHeadline.Text = "正在扫描目录...";
        AppendLog($"开始扫描：{options.TargetDirectory}");

        _cts = new CancellationTokenSource();
        try
        {
            var found = await _engine.ScanAsync(
                options,
                onScanProgress: (scanned, matchedBytes, dir) =>
                {
                    Dispatcher.InvokeAsync(() =>
                    {
                        TxtCurrentFile.Text = $"已遍历 {scanned} 个文件 | 匹配总计 {ColdFileItem.FormatBytes(matchedBytes)} | {dir}";
                    });
                },
                log: AppendLog,
                ct: _cts.Token);

            foreach (var f in found) _files.Add(f);

            int pendingCount = found.Count(x => x.IsSelected && x.Status == FileRefreshStatus.Pending);
            long pendingBytes = found.Where(x => x.IsSelected && x.Status == FileRefreshStatus.Pending).Sum(x => x.SizeBytes);

            TxtListSummary.Text = $"共 {found.Count} 个文件，待刷新 {pendingCount} 个（{ColdFileItem.FormatBytes(pendingBytes)}）";
            TxtStatusHeadline.Text = $"扫描完成：发现 {pendingCount} 个待刷新冷数据文件（{ColdFileItem.FormatBytes(pendingBytes)}）";
            TxtStatsSummary.Text = $"待刷新: {pendingCount} | 完成: 0 | 跳过: {found.Count - pendingCount} | 失败: 0";
            AppendLog($"扫描完成：匹配 {found.Count} 个文件，其中待刷新 {pendingCount} 个（{ColdFileItem.FormatBytes(pendingBytes)}）。");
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
            PbOverall.IsIndeterminate = false;
            PbOverall.Value = 0;
            SetBusyState(false, isScanning: false);
        }
    }

    private async void BtnStart_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (!TryBuildOptions(out var options)) return;

        int pendingCount = _files.Count(x => x.IsSelected && x.Status == FileRefreshStatus.Pending);
        if (pendingCount == 0)
        {
            MessageBox.Show("当前没有处于“待刷新”且被勾选的文件，请先扫描冷数据。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SetBusyState(true, isScanning: false);
        _pauseEvent.Set();
        _isPaused = false;
        BtnPause.Content = "暂停";

        _cts = new CancellationTokenSource();
        TxtStatusHeadline.Text = $"正在安全刷新 {pendingCount} 个文件...";
        AppendLog($"开始刷新 {pendingCount} 个文件 | 校验={options.HashAlgorithm} | 并发={options.MaxConcurrency} | 时间策略={options.PostTimestampMode}");

        try
        {
            await _engine.RefreshAsync(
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
                ct: _cts.Token);

            TxtStatusHeadline.Text = "冷数据刷新任务已完成！";
            AppendLog("刷新任务全部完成。");
        }
        catch (OperationCanceledException)
        {
            TxtStatusHeadline.Text = "已安全停止（所有已完成文件均已校验并保存断点，未完成文件未受损）";
            AppendLog("用户安全停止了刷新任务。");
        }
        catch (Exception ex)
        {
            TxtStatusHeadline.Text = "刷新过程中出现异常";
            AppendLog($"[错误] 刷新异常：{ex.Message}");
            MessageBox.Show($"刷新异常：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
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
            TxtStatusHeadline.Text = "已继续刷新...";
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
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            MessageBox.Show("请先选择需要扫描恢复的目标目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SetBusyState(true, isScanning: true);
        PbOverall.IsIndeterminate = true;
        TxtStatusHeadline.Text = "正在扫描并恢复/清理残留临时文件...";
        try
        {
            var report = await Task.Run(() => RecoveryManager.RecoverAndClean(dir, AppendLog));
            string summary = $"扫描完成：\n- 自动恢复缺失原文件的备份 (.cdrbak)：{report.RestoredBackups} 个\n- 清理已完成替换的旧备份 (.cdrbak)：{report.DeletedBackupFiles} 个\n- 清理未完成临时副本 (.cdrtmp)：{report.DeletedTempFiles} 个\n- 失败：{report.Errors} 个";
            TxtStatusHeadline.Text = $"恢复/清理完成（恢复 {report.RestoredBackups}，清理 {report.DeletedTempFiles + report.DeletedBackupFiles}）";
            AppendLog(summary.Replace('\n', ' '));
            MessageBox.Show(summary, "恢复/清理结果", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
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
            if (f.Status == FileRefreshStatus.Pending) f.IsSelected = true;
        }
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
        BtnScan.IsEnabled = !busy;
        BtnBrowse.IsEnabled = !busy;
        BtnRecover.IsEnabled = !busy;
        BtnClearHistory.IsEnabled = !busy;
        BtnStart.IsEnabled = !busy && _files.Any(x => x.Status == FileRefreshStatus.Pending);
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

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_isBusy)
        {
            var res = MessageBox.Show(
                "任务正在运行中。退出前将安全中止当前操作（不会丢失任何文件），确认退出吗？",
                "确认退出", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            _pauseEvent.Set();
            _cts?.Cancel();
        }
    }
}
