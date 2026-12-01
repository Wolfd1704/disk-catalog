namespace DiskCatalog.Services;

public sealed class ScanOptions
{
    public bool SkipHiddenSystem { get; init; } = true;
    public bool SkipReparse { get; init; } = true;
}

public sealed record ScanProgress(
    string CurrentPath,
    long FolderCount,
    long FileCount,
    long TotalBytes,
    long ErrorCount,
    TimeSpan Elapsed);

public sealed class ScanResult
{
    public long FolderCount { get; set; }
    public long FileCount { get; set; }
    public long TotalBytes { get; set; }
    public long ErrorCount { get; set; }
    public TimeSpan Elapsed { get; set; }
    public bool Canceled { get; set; }
}
