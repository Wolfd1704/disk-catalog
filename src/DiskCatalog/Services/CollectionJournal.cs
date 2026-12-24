using System.Globalization;
using System.IO;
using System.Text;

namespace DiskCatalog.Services;

/// <summary>
/// Что уже собрано и куда. Лежит в самом архиве, поэтому переезжает вместе с ним. Запись о папке
/// появляется, когда все её файлы скопированы и сверены; по журналу, а не по файлам в архиве,
/// программа знает, что повторно копировать не нужно, даже если снимки уже разобраны.
/// </summary>
public sealed class CollectionJournal
{
    public const string FolderName = "_Сбор";
    public const string FileName = "Журнал сбора.txt";

    private const string UnitRecord = "съёмка";
    private const string FolderRecord = "папка";
    private const int ColumnCount = 10;

    private readonly record struct Content(long Files, long Bytes);

    private readonly object _lock = new();
    private readonly Dictionary<string, List<Content>> _folders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _targets = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _filePath;

    private CollectionJournal(string filePath) => _filePath = filePath;

    /// <summary>Архив не выбран или не подключён: собранным ничего не считается.</summary>
    public static CollectionJournal Empty { get; } = new("");

    public static CollectionJournal Load(string archiveRoot)
    {
        var journal = new CollectionJournal(Path.Combine(archiveRoot, FolderName, FileName));
        if (!File.Exists(journal._filePath)) return journal;

        foreach (var line in File.ReadLines(journal._filePath, Encoding.UTF8))
        {
            // Заголовок и строка, оборванная отключением питания, не разбираются и пропускаются.
            var cells = line.Split('\t');
            if (cells.Length != ColumnCount) continue;
            if (cells[1] == UnitRecord)
            {
                journal._targets[KeyOf(cells[2], cells[4])] = cells[5];
            }
            else if (cells[1] == FolderRecord &&
                     TryRead(cells[6], out var files) && TryRead(cells[7], out var bytes) &&
                     TryRead(cells[8], out var listedFiles) && TryRead(cells[9], out var listedBytes))
            {
                journal.Remember(cells[2], cells[4], new Content(files, bytes), new Content(listedFiles, listedBytes));
            }
        }

        return journal;
    }

    /// <summary>Собраны ли файлы, лежащие прямо в папке. Если их состав с тех пор изменился — нет.</summary>
    public bool IsCollected(string serial, string path, long files, long bytes)
    {
        lock (_lock)
        {
            return _folders.TryGetValue(KeyOf(serial, path), out var contents) &&
                   contents.Contains(new Content(files, bytes));
        }
    }

    /// <summary>Папка в архиве, выбранная для съёмки, когда её начали копировать.</summary>
    public string? TargetOf(string serial, string unitKey)
    {
        lock (_lock) return _targets.GetValueOrDefault(KeyOf(serial, unitKey));
    }

    /// <summary>Начинали ли копировать часть папки отдельной строкой.</summary>
    public bool HasPartsOf(string serial, string path)
    {
        var prefix = KeyOf(serial, path) + "\\";
        lock (_lock) return _targets.Keys.Any(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    public void StartUnit(string serial, string diskTitle, string unitKey, string target)
    {
        lock (_lock)
        {
            Append(UnitRecord, serial, diskTitle, unitKey, target, "", "", "", "");
            _targets[KeyOf(serial, unitKey)] = target;
        }
    }

    /// <param name="files">Сколько файлов скопировано на самом деле.</param>
    /// <param name="listedFiles">Сколько их значится в слепке: скрытые файлы он не считает.</param>
    public void AddFolder(string serial, string diskTitle, string path, string target,
        long files, long bytes, long listedFiles, long listedBytes)
    {
        lock (_lock)
        {
            Append(FolderRecord, serial, diskTitle, path, target,
                Write(files), Write(bytes), Write(listedFiles), Write(listedBytes));
            Remember(serial, path, new Content(files, bytes), new Content(listedFiles, listedBytes));
        }
    }

    private void Remember(string serial, string path, Content copied, Content listed)
    {
        var key = KeyOf(serial, path);
        if (!_folders.TryGetValue(key, out var contents)) _folders[key] = contents = new List<Content>(1);
        if (!contents.Contains(copied)) contents.Add(copied);
        if (!contents.Contains(listed)) contents.Add(listed);
    }

    private void Append(params string[] cells)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        using var stream = new FileStream(_filePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        var text = new StringBuilder();
        if (stream.Length == 0)
        {
            text.Append('\uFEFF').AppendJoin('\t', "Время", "Запись", "Серийный номер", "Диск", "Папка на диске",
                "Папка в архиве", "Файлов", "Байт", "Файлов в слепке", "Байт в слепке").Append("\r\n");
        }
        else
        {
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() != '\n') text.Append("\r\n");
        }

        text.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        foreach (var cell in cells) text.Append('\t').Append(cell.Replace('\t', ' '));
        text.Append("\r\n");

        stream.Seek(0, SeekOrigin.End);
        stream.Write(Encoding.UTF8.GetBytes(text.ToString()));
        stream.Flush(true);
    }

    private static string KeyOf(string serial, string path) => serial + "|" + path;

    private static string Write(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static bool TryRead(string text, out long value) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
