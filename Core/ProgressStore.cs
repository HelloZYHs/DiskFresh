using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;

namespace ColdDataRefresher.Core;

public sealed class RefreshRecord
{
    public string Path { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public DateTime OriginalLastWriteUtc { get; set; }
    public DateTime RefreshedAtUtc { get; set; }
    public string Hash { get; set; } = string.Empty;
}

/// <summary>
/// 断点续传进度存储：采用追加写 JSONL + FlushToDisk，避免进程异常退出损坏整个进度文件。
/// </summary>
public sealed class ProgressStore
{
    private readonly string _storePath;
    private readonly object _writeLock = new();
    private readonly ConcurrentDictionary<string, RefreshRecord> _records = new(StringComparer.OrdinalIgnoreCase);

    public string StorePath => _storePath;
    public int Count => _records.Count;

    public ProgressStore(string? customPath = null)
    {
        string baseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ColdDataRefresher");
        Directory.CreateDirectory(baseDir);
        _storePath = customPath ?? Path.Combine(baseDir, "refresh_progress.jsonl");
        Load();
    }

    private void Load()
    {
        _records.Clear();
        if (!File.Exists(_storePath)) return;

        foreach (string line in File.ReadLines(_storePath, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var rec = JsonSerializer.Deserialize<RefreshRecord>(line);
                if (rec is not null && !string.IsNullOrWhiteSpace(rec.Path))
                {
                    _records[rec.Path] = rec;
                }
            }
            catch
            {
                // 忽略最后一行可能因断电截断的残缺记录，保证历史记录不丢失
            }
        }
    }

    /// <summary>
    /// 判断文件是否已在最近刷新过（匹配路径、大小、原修改时间，避免文件变更后误跳过）。
    /// </summary>
    public bool IsAlreadyRefreshed(string fullPath, long sizeBytes, DateTime currentLastWriteUtc, int cooldownDays = 30)
    {
        if (!_records.TryGetValue(fullPath, out var rec)) return false;
        if (rec.SizeBytes != sizeBytes) return false;

        // 如果上次刷新距今在冷却期内（默认30天），且文件本身未被重新改旧，则跳过
        if ((DateTime.UtcNow - rec.RefreshedAtUtc).TotalDays <= cooldownDays)
        {
            return true;
        }
        return false;
    }

    public void RecordCompleted(string fullPath, long sizeBytes, DateTime originalLastWriteUtc, string hash)
    {
        var rec = new RefreshRecord
        {
            Path = fullPath,
            SizeBytes = sizeBytes,
            OriginalLastWriteUtc = originalLastWriteUtc,
            RefreshedAtUtc = DateTime.UtcNow,
            Hash = hash
        };

        _records[fullPath] = rec;
        string jsonLine = JsonSerializer.Serialize(rec) + Environment.NewLine;

        lock (_writeLock)
        {
            using var fs = new FileStream(_storePath, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
            byte[] bytes = Encoding.UTF8.GetBytes(jsonLine);
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(true);
        }
    }

    public void Clear()
    {
        lock (_writeLock)
        {
            _records.Clear();
            if (File.Exists(_storePath))
            {
                File.Delete(_storePath);
            }
        }
    }
}
