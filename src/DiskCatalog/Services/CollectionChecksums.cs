using System.Globalization;
using System.IO;
using System.Text;

namespace DiskCatalog.Services;

/// <summary>Файл и его сумма. Имя на диске и имя в архиве могут отличаться: «IMG_1 (2).CR2».</summary>
public readonly record struct FileSum(string SourceName, string ArchiveName, long Size, DateTime ModifiedUtc, FileHash Hash);

/// <summary>Файлы одной папки. Serial пуст, если известен только файл архива; ArchiveFolder — null, если только файл диска.</summary>
public sealed record SumBlock(string Serial, string SourceFolder, string? ArchiveFolder, IReadOnlyList<FileSum> Files);

/// <summary>
/// Контрольные суммы собранных файлов: какой файл диска каким файлом архива стал. По ним проверка
/// диска перед очисткой не читает заново то, что уже прочитано и сверено при сборе.
/// Лежат в архиве рядом с журналом, дописываются в конец.
/// </summary>
public sealed class CollectionChecksums
{
    public const string FileName = "Контрольные суммы.txt";

    private const string CollectedRecord = "собрано";
    private const string ArchiveRecord = "в архиве";
    private const string SourceRecord = "на диске";
    private const string FileRecord = "файл";
    private const string TimeFormat = "yyyy-MM-ddTHH:mm:ss.fffffffZ";

    public readonly record struct Known(long Size, DateTime ModifiedUtc, FileHash Hash);

    /// <summary>Файлы архива: путь внутри архива → сумма.</summary>
    public Dictionary<string, Known> Archive { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Файлы одного диска: путь на диске → сумма.</summary>
    public Dictionary<string, Known> Source { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static string PathIn(string archiveRoot) => Path.Combine(archiveRoot, CollectionJournal.FolderName, FileName);

    public static CollectionChecksums Load(string archiveRoot, string serial)
    {
        var sums = new CollectionChecksums();
        var path = PathIn(archiveRoot);
        if (!File.Exists(path)) return sums;

        string? sourceFolder = null, archiveFolder = null;
        foreach (var line in File.ReadLines(path, Encoding.UTF8))
        {
            // Строка, оборванная отключением питания, не разбирается и пропускается вместе с файлами своей папки.
            var cells = line.Split('\t');
            if (cells[0] != FileRecord)
            {
                var whole = cells.Length == 4;
                sourceFolder = whole && cells[0] is CollectedRecord or SourceRecord && cells[1] == serial ? cells[2] : null;
                archiveFolder = whole && cells[0] is CollectedRecord or ArchiveRecord ? cells[3] : null;
                continue;
            }

            if (cells.Length != 6 || !FileHash.TryParse(cells[1], out var hash) ||
                !long.TryParse(cells[2], NumberStyles.None, CultureInfo.InvariantCulture, out var size) ||
                !DateTime.TryParseExact(cells[3], TimeFormat, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var modified))
            {
                continue;
            }

            var known = new Known(size, modified, hash);
            if (sourceFolder is not null) sums.Source[DiskFiles.Join(sourceFolder, cells[4])] = known;
            if (archiveFolder is not null) sums.Archive[DiskFiles.Join(archiveFolder, cells[5])] = known;
        }

        return sums;
    }

    public static void Append(string archiveRoot, IEnumerable<SumBlock> blocks)
    {
        var path = PathIn(archiveRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        var text = new StringBuilder();
        if (stream.Length == 0)
        {
            text.Append("\uFEFFSHA-256 собранных файлов. По этому списку программа проверяет диск перед очисткой, не удаляйте его.\r\n");
        }
        else
        {
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() != '\n') text.Append("\r\n");
        }

        void Line(params string[] cells) => text.AppendJoin('\t', cells.Select(c => c.Replace('\t', ' '))).Append("\r\n");

        foreach (var block in blocks)
        {
            Line(block.ArchiveFolder is null ? SourceRecord : block.Serial.Length == 0 ? ArchiveRecord : CollectedRecord,
                block.Serial, block.SourceFolder, block.ArchiveFolder ?? "");
            foreach (var file in block.Files)
            {
                Line(FileRecord, file.Hash.ToString(), file.Size.ToString(CultureInfo.InvariantCulture),
                    file.ModifiedUtc.ToString(TimeFormat, CultureInfo.InvariantCulture), file.SourceName, file.ArchiveName);
            }
        }

        stream.Seek(0, SeekOrigin.End);
        stream.Write(Encoding.UTF8.GetBytes(text.ToString()));
        stream.Flush(true);
    }
}
