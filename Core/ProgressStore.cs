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
    public DateTime? FinalLastWriteUtc { get; set; }
    public DateTime RefreshedAtUtc { get; set; }
    public string Hash { get; set; } = string.Empty;
}

/// <summary>
/// 断点续传进度存储：采用追加写 JSONL + FlushToDisk，避免进程异常退出损坏整个进度文件；
/// 加载时自动检测冗余行数并原子压缩。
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
        if (customPath is not null)
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(customPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            _storePath = customPath;
        }
        else
        {
            string baseDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ColdDataRefresher");
            Directory.CreateDirectory(baseDir);
            _storePath = Path.Combine(baseDir, "refresh_progress.jsonl");
        }
        Load();
    }

    private void Load()
    {
        _records.Clear();
        if (!File.Exists(_storePath)) return;

        int totalLines = 0;
        foreach (string line in File.ReadLines(_storePath, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            totalLines++;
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

        // 若历史重复记录过多（超过 500 行且冗余度 > 2 倍），原子压缩进度文件
        if (totalLines >= 500 && totalLines > _records.Count * 2)
        {
            Compact();
        }
    }

    /// <summary>
    /// 判断文件是否已在最近刷新过：同时比对路径、体积、刷新后修改时间（允许 2 秒文件系统精度误差）以及冷却期，
    /// 避免同体积改写文件后被错误跳过。
    /// </summary>
    public bool IsAlreadyRefreshed(string fullPath, long sizeBytes, DateTime currentLastWriteUtc, int cooldownDays = 30)
    {
        if (!_records.TryGetValue(fullPath, out var rec)) return false;
        if (rec.SizeBytes != sizeBytes) return false;

        DateTime expectedLastWriteUtc = rec.FinalLastWriteUtc ?? rec.OriginalLastWriteUtc;
        if (Math.Abs((currentLastWriteUtc - expectedLastWriteUtc).TotalSeconds) > 2.0)
            return false;

        if ((DateTime.UtcNow - rec.RefreshedAtUtc).TotalDays <= cooldownDays)
            return true;

        return false;
    }

    public void RecordCompleted(
        string fullPath,
        long sizeBytes,
        DateTime originalLastWriteUtc,
        DateTime finalLastWriteUtc,
        string hash)
    {
        var rec = new RefreshRecord
        {
            Path = fullPath,
            SizeBytes = sizeBytes,
            OriginalLastWriteUtc = originalLastWriteUtc,
            FinalLastWriteUtc = finalLastWriteUtc,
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
            fs.Flush(flushToDisk: true);
        }
    }

    public void Compact()
    {
        lock (_writeLock)
        {
            string tempPath = _storePath + ".compact.tmp";
            string bakPath = _storePath + ".compact.bak";
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.SequentialScan))
                using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    foreach (var rec in _records.Values)
                    {
                        writer.WriteLine(JsonSerializer.Serialize(rec));
                    }
                    writer.Flush();
                    fs.Flush(flushToDisk: true);
                }

                if (File.Exists(_storePath))
                {
                    Win32SafeFile.AtomicReplace(_storePath, tempPath, bakPath, ignoreAclAndMergeErrors: true);
                    try { if (File.Exists(bakPath)) File.Delete(bakPath); } catch { }
                }
                else
                {
                    File.Move(tempPath, _storePath);
                }
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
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
