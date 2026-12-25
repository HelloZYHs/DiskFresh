using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;

namespace ColdDataRefresher.Core;

public enum TimeFilterMode
{
    OlderThanDays = 0,
    BeforeSpecificDate = 1,
    AllFiles = 2
}

public enum TimeFieldType
{
    LastWriteTime = 0,
    CreationTime = 1
}

public enum HashAlgorithmType
{
    Sha256 = 0,
    Crc32 = 1,
    XxHash64 = 2
}

public enum PostRefreshTimestampMode
{
    KeepOriginal = 0,
    SetToNow = 1,
    CustomTime = 2
}

public enum FileRefreshStatus
{
    Pending,
    Probing,
    Refreshing,
    Verifying,
    Swapping,
    Completed,
    SkippedFast,
    SkippedAlreadyDone,
    SkippedLockedOrSystem,
    SkippedNoSpace,
    Failed
}

public sealed class RefreshOptions
{
    public string TargetDirectory { get; set; } = string.Empty;
    public TimeFilterMode TimeFilterMode { get; set; } = TimeFilterMode.OlderThanDays;
    public int ColdDays { get; set; } = 300;
    public DateTime CutoffLocalTime { get; set; } = DateTime.Now.AddDays(-300);
    public TimeFieldType FilterTimeField { get; set; } = TimeFieldType.LastWriteTime;

    public double MinFileSizeMB { get; set; } = 1.0;
    public bool SkipSystemAndHidden { get; set; } = true;
    public bool SkipReadOnly { get; set; } = true;
    public bool SkipCompressed { get; set; } = true;
    public bool SkipAlreadyRefreshed { get; set; } = true;

    public bool EnableSpeedProbe { get; set; } = false;
    public double SpeedThresholdMBps { get; set; } = 150.0;
    public int ProbeSampleMB { get; set; } = 16;

    public HashAlgorithmType HashAlgorithm { get; set; } = HashAlgorithmType.Sha256;
    public bool UseNoBufferingDirectRead { get; set; } = true;
    public bool IgnoreAclAndMergeErrors { get; set; } = false;

    public PostRefreshTimestampMode PostTimestampMode { get; set; } = PostRefreshTimestampMode.KeepOriginal;
    public DateTime CustomPostLocalTime { get; set; } = DateTime.Now;
    public bool CustomTimeAlsoUpdatesCreation { get; set; } = false;

    public int MaxConcurrency { get; set; } = 1;
    public double MaxWriteSpeedMBps { get; set; } = 0; // 0 = 不限速
    public double CooldownAfterGB { get; set; } = 0;   // 0 = 不启用批间冷却
    public int CooldownSeconds { get; set; } = 10;

    public long MinFreeSpaceMarginBytes { get; set; } = 256L * 1024 * 1024;
    public bool ExcludeCommonSystemDirs { get; set; } = true;
}

public sealed class VolumeSafetyInfo
{
    public string RootPath { get; init; } = string.Empty;
    public bool IsNetworkPath { get; init; }
    public DriveType DriveType { get; init; } = DriveType.Unknown;
    public string FileSystem { get; init; } = "未知";
    public bool IsNtfs { get; init; }
    public bool? IsSsd { get; init; }
    public string SummaryText { get; init; } = "未知存储";
    public bool HasSafetyWarning { get; init; }
    public string WarningMessage { get; init; } = string.Empty;
}

public sealed class ColdFileItem : INotifyPropertyChanged
{
    private bool _isSelected = true;
    private FileRefreshStatus _status = FileRefreshStatus.Pending;
    private double _readSpeedMBps;
    private double _writeSpeedMBps;
    private double _baselineReadSpeedMBps;
    private double _postRefreshReadSpeedMBps;
    private string _message = "待刷新";
    private DateTime _displayTime;

    public required string FullPath { get; init; }
    public required string RelativePath { get; init; }
    public required long SizeBytes { get; init; }
    public DateTime OriginalLastWriteUtc { get; init; }
    public DateTime OriginalCreationUtc { get; init; }

    public DateTime DisplayTime
    {
        get => _displayTime;
        set { _displayTime = value; OnPropertyChanged(); OnPropertyChanged(nameof(DisplayTimeText)); }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    public FileRefreshStatus Status
    {
        get => _status;
        set { _status = value; OnPropertyChanged(); OnPropertyChanged(nameof(StatusText)); }
    }

    public double ReadSpeedMBps
    {
        get => _readSpeedMBps;
        set { _readSpeedMBps = value; OnPropertyChanged(); OnPropertyChanged(nameof(SpeedText)); }
    }

    public double WriteSpeedMBps
    {
        get => _writeSpeedMBps;
        set { _writeSpeedMBps = value; OnPropertyChanged(); OnPropertyChanged(nameof(SpeedText)); }
    }

    public double BaselineReadSpeedMBps
    {
        get => _baselineReadSpeedMBps;
        set { _baselineReadSpeedMBps = value; OnPropertyChanged(); OnPropertyChanged(nameof(SpeedText)); }
    }

    public double PostRefreshReadSpeedMBps
    {
        get => _postRefreshReadSpeedMBps;
        set { _postRefreshReadSpeedMBps = value; OnPropertyChanged(); OnPropertyChanged(nameof(SpeedText)); }
    }

    public string Message
    {
        get => _message;
        set { _message = value; OnPropertyChanged(); }
    }

    public string SizeText => FormatBytes(SizeBytes);
    public string DisplayTimeText => DisplayTime.ToString("yyyy-MM-dd HH:mm:ss");

    public string SpeedText
    {
        get
        {
            if (BaselineReadSpeedMBps > 0 && PostRefreshReadSpeedMBps > 0)
            {
                double ratio = PostRefreshReadSpeedMBps / Math.Max(BaselineReadSpeedMBps, 0.1);
                return $"{BaselineReadSpeedMBps:F0} → {PostRefreshReadSpeedMBps:F0} MB/s ({ratio:F1}x)";
            }
            if (PostRefreshReadSpeedMBps > 0)
                return $"刷新后读 {PostRefreshReadSpeedMBps:F0} MB/s";
            if (WriteSpeedMBps > 0)
                return $"读 {ReadSpeedMBps:F0} / 写 {WriteSpeedMBps:F0} MB/s";
            if (BaselineReadSpeedMBps > 0)
                return $"直读 {BaselineReadSpeedMBps:F0} MB/s";
            if (ReadSpeedMBps > 0)
                return $"读 {ReadSpeedMBps:F0} MB/s";
            return "-";
        }
    }

    public string StatusText => Status switch
    {
        FileRefreshStatus.Pending => "待刷新",
        FileRefreshStatus.Probing => "测速中...",
        FileRefreshStatus.Refreshing => "写入中...",
        FileRefreshStatus.Verifying => "校验中...",
        FileRefreshStatus.Swapping => "原子替换...",
        FileRefreshStatus.Completed => "已完成",
        FileRefreshStatus.SkippedFast => "速度正常(跳过)",
        FileRefreshStatus.SkippedAlreadyDone => "已刷新过(跳过)",
        FileRefreshStatus.SkippedLockedOrSystem => "占用/受限(跳过)",
        FileRefreshStatus.SkippedNoSpace => "空间不足(跳过)",
        FileRefreshStatus.Failed => "失败",
        _ => Status.ToString()
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double val = bytes;
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }
        return idx == 0 ? $"{bytes} B" : $"{val:F2} {units[idx]}";
    }
}

public sealed class ProgressSnapshot
{
    public int TotalFiles { get; init; }
    public int ProcessedFiles { get; init; }
    public int CompletedFiles { get; init; }
    public int SkippedFiles { get; init; }
    public int FailedFiles { get; init; }
    public long TotalBytes { get; init; }
    public long ProcessedBytes { get; init; }
    public long ActualWrittenBytes { get; init; }
    public long SkippedBytes { get; init; }
    public double CurrentFilePercent { get; init; }
    public string CurrentFileName { get; init; } = string.Empty;
    public double InstantSpeedMBps { get; init; }
    public TimeSpan Elapsed { get; init; }
    public TimeSpan? EstimatedRemaining { get; init; }
}

public sealed class RecoveryReport
{
    public int RestoredBackups { get; set; }
    public int PreservedSuspiciousBackups { get; set; }
    public int DeletedTempFiles { get; set; }
    public int DeletedBackupFiles { get; set; }
    public int DeletedMetaFiles { get; set; }
    public int Errors { get; set; }
    public List<string> Details { get; } = [];
}

public sealed class ReadOnlyBenchmarkSummary
{
    public int TestedFiles { get; set; }
    public int DirectReadFiles { get; set; }
    public int SlowFiles { get; set; }
    public int ErrorFiles { get; set; }
    public long TotalBytesRead { get; set; }
    public double AverageSpeedMBps { get; set; }
    public double MinSpeedMBps { get; set; }
    public double MaxSpeedMBps { get; set; }
    public int ComparedFiles { get; set; }
    public double AvgBeforeSpeedMBps { get; set; }
    public double AvgAfterSpeedMBps { get; set; }
    public TimeSpan Elapsed { get; set; }
}
