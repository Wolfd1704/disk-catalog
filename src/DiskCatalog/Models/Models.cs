using DiskCatalog.Services;

namespace DiskCatalog.Models;

public sealed class DriveRow
{
    public string RootPath { get; init; } = "";
    public string Mount => RootPath.TrimEnd('\\');
    public string Letter => Mount;
    public string Label { get; init; } = "";
    public string Serial { get; init; } = "";
    public string Fs { get; init; } = "";
    public long TotalSize { get; init; }
    public long FreeSpace { get; init; }
    public string SizeText => Format.Bytes(TotalSize);
    public string FreeText => Format.Bytes(FreeSpace);
    public string LabelText => string.IsNullOrWhiteSpace(Label) ? "Без метки" : Label;
    public string CatalogText { get; set; } = "";
}

public sealed record VolumeStatus(long LastScanMs, long FolderCount);

public sealed class VolumeRow
{
    public long Id { get; init; }
    public string Label { get; init; } = "";
    public string Serial { get; init; } = "";
    public string Fs { get; init; } = "";
    public long SizeBytes { get; init; }
    public long LastScanMs { get; init; }
    public long FolderCount { get; init; }
    public long FileCount { get; init; }
    public long TotalBytes { get; init; }
    public int? DiskNo { get; init; }
    public string Description { get; init; } = "";
    public string Comment { get; init; } = "";
    public string Mount { get; set; } = "";

    /// <summary>Фактически свободное место, если диск сейчас подключён. Иначе null — оценка по слепку.</summary>
    public long? ActualFreeBytes { get; set; }

    public string LabelText => string.IsNullOrWhiteSpace(Label) ? "Без метки" : Label;
    public string MountText => string.IsNullOrEmpty(Mount) ? "не подключён" : Mount;
    public string SizeText => Format.Bytes(SizeBytes);
    public string FoldersText => Format.Number(FolderCount);
    public string FilesText => Format.Number(FileCount);
    public string DataSizeText => Format.Bytes(TotalBytes);
    public string LastScanText => Format.Date(LastScanMs);
    public string DiskNoText => DiskNo is > 0 ? DiskNo.Value.ToString() : "—";
    public string DescriptionText => string.IsNullOrWhiteSpace(Description) ? "—" : Description;
    public string CommentText => string.IsNullOrWhiteSpace(Comment) ? "—" : Comment;
    public string DiskTitle => string.IsNullOrWhiteSpace(Description) ? LabelText : Description;
    public string DiskSubtitle => $"{Serial} · {Fs} · {SizeText}";

    /// <summary>Свободное место: фактическое для подключённого диска, иначе оценка «объём тома − данные слепка».</summary>
    public long FreeBytes => ActualFreeBytes ?? Math.Max(0, SizeBytes - TotalBytes);
    public bool FreeIsEstimated => ActualFreeBytes is null;
    public double FillPercent => SizeBytes <= 0
        ? 0
        : Math.Clamp((SizeBytes - FreeBytes) * 100.0 / SizeBytes, 0, 100);

    public string FreeText => SizeBytes <= 0 && ActualFreeBytes is null
        ? "—"
        : (FreeIsEstimated ? "≈ " : "") + Format.Bytes(FreeBytes);

    public string FillText => SizeBytes <= 0 && ActualFreeBytes is null
        ? "—"
        : $"{FillPercent:0}%";

    public string FreeTooltip => ActualFreeBytes is not null
        ? "Фактически свободно на подключённом диске."
        : SizeBytes <= 0
            ? "Объём тома неизвестен — подключите диск."
            : $"Оценка по последнему слепку: {SizeText} − {DataSizeText}. " +
              "Подключите диск, чтобы увидеть фактическое значение.";

    public string FillTooltip
    {
        get
        {
            if (SizeBytes <= 0 && ActualFreeBytes is null) return "Заполнение неизвестно.";
            var source = ActualFreeBytes is not null
                ? "по подключённому диску"
                : "оценка по последнему слепку";
            return $"{FillText} занято, свободно {FreeText} ({source}).\n" +
                   "Цвет: зелёный — до 70%, жёлтый — 70–90%, красный — больше 90%.";
        }
    }
}

public sealed class SearchHit
{
    public long VolumeId { get; init; }
    public string VolumeLabel { get; init; } = "";
    public string Serial { get; init; } = "";
    public int? DiskNo { get; init; }
    public string Description { get; init; } = "";
    public string Name { get; init; } = "";
    public string RelativePath { get; init; } = "";
    public long SizeBytes { get; init; }
    public long FilesTotal { get; init; }
    public long DirsTotal { get; init; }
    public long ModifiedMs { get; init; }

    public string DisplayPath { get; set; } = "";
    public string SizeText => Format.Bytes(SizeBytes);
    public string FilesText => Format.Number(FilesTotal);
    public string DirsText => Format.Number(DirsTotal);
    public string ModifiedText => Format.Date(ModifiedMs);
    public string DiskNoText => DiskNo is > 0 ? DiskNo.Value.ToString() : "—";
    public string DiskTitle => string.IsNullOrWhiteSpace(Description)
        ? (string.IsNullOrWhiteSpace(VolumeLabel) ? "Без метки" : VolumeLabel)
        : Description;
}

public sealed class DiskMatch
{
    public long VolumeId { get; init; }
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public int FolderCount { get; init; }
    public long TotalSizeBytes { get; init; }
    public List<SearchHit> Hits { get; init; } = new();

    public string FoldersText => Format.Number(FolderCount);
    public string TotalSizeText => Format.Bytes(TotalSizeBytes);
}

public sealed class DuplicateGroup
{
    public string Name { get; init; } = "";
    public string NameNorm { get; init; } = "";
    public int DiskCount { get; init; }
    public int FolderCount { get; init; }
    public long TotalSizeBytes { get; init; }

    public string DiskCountText => Format.Number(DiskCount);
    public string FolderCountText => Format.Number(FolderCount);
    public string TotalSizeText => Format.Bytes(TotalSizeBytes);
}

public sealed class DuplicateDetail
{
    public string VolumeTitle { get; init; } = "";
    public string Serial { get; init; } = "";
    public int? DiskNo { get; init; }
    public string Description { get; init; } = "";
    public string DisplayPath { get; set; } = "";
    public long SizeBytes { get; init; }
    public long FilesTotal { get; init; }
    public long ModifiedMs { get; init; }

    public string SizeText => Format.Bytes(SizeBytes);
    public string FilesText => Format.Number(FilesTotal);
    public string ModifiedText => Format.Date(ModifiedMs);
    public string DiskNoText => DiskNo is > 0 ? DiskNo.Value.ToString() : "—";
    public string DiskTitle => string.IsNullOrWhiteSpace(Description)
        ? (string.IsNullOrWhiteSpace(VolumeTitle) ? "Без метки" : VolumeTitle)
        : Description;
}

public sealed class SearchResult
{
    public List<SearchHit> Hits { get; init; } = new();
    public bool Truncated { get; init; }
}

public sealed record DbStats(int VolumeCount, long FolderCount, long FileCount, long TotalBytes);

public sealed class ImportResult
{
    public int Added { get; set; }
    public int Updated { get; set; }
    public int Skipped { get; set; }
    public int NumbersAssigned { get; set; }
}
