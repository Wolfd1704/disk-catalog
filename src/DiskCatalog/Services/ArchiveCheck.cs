using System.Diagnostics;
using System.IO;
using System.Text;
using static DiskCatalog.Services.DiskFiles;

namespace DiskCatalog.Services;

/// <param name="Title">Что происходит: этап или файл, который сейчас читается.</param>
public sealed record ArchiveCheckProgress(
    string Title,
    long BytesDone,
    long BytesTotal,
    long FilesFound,
    long FilesMissing,
    TimeSpan Reading);

/// <param name="WasCollected">Файл попадал в архив, но сейчас его там нет: удалён или изменён.</param>
public sealed record MissingFile(string Path, long Size, bool WasCollected);

public sealed record MissingGroup(string Title, long Bytes, IReadOnlyList<MissingFile> Files);

public sealed class ArchiveCheckResult
{
    /// <summary>Все файлы диска, кроме служебных и пустых.</summary>
    public long Files { get; set; }
    public long Bytes { get; set; }
    public long Ignored { get; set; }

    public long FilesFound { get; set; }
    public long BytesFound { get; set; }
    public List<MissingFile> Missing { get; } = new();

    /// <summary>Файлы и папки диска, которые не прочитались: про них ничего утверждать нельзя.</summary>
    public List<string> Errors { get; } = new();

    /// <summary>Что не прочиталось в архиве: такие файлы не засчитываются.</summary>
    public List<string> ArchiveErrors { get; } = new();

    public string StopReason { get; set; } = "";
    public bool Canceled { get; set; }
    public TimeSpan Elapsed { get; set; }

    public bool IsComplete => !Canceled && StopReason.Length == 0;
    public bool AllFound => IsComplete && Missing.Count == 0 && Errors.Count == 0;
}

/// <summary>
/// Проверка диска перед очисткой: есть ли каждый его файл в архиве прямо сейчас. Файлы сравниваются
/// по содержимому, поэтому имена и папки могут быть любыми. Файл архива засчитывается, если он лежит
/// на месте с тем же размером и датой, что при сверке; перемещённые читаются заново.
/// На диске ничего не меняется, в архив дописываются только контрольные суммы.
/// </summary>
public sealed class ArchiveCheck
{
    /// <summary>Сюда по инструкции откладывают дубли перед удалением, поэтому архивом эта папка не считается.</summary>
    private const string DuplicatesFolder = "_Дубли";

    /// <summary>Корзина digiKam: её содержимое скоро удалят.</summary>
    private const string DigiKamTrash = ".dtrash";

    private const int RecordsToSave = 500;
    private static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(30);

    /// <summary>Файловые системы округляют дату по-разному, самая грубая — до двух секунд.</summary>
    private static readonly TimeSpan DateTolerance = TimeSpan.FromSeconds(2);

    private static readonly HashSet<string> ServiceFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Thumbs.db",
        "desktop.ini",
        ".DS_Store"
    };

    private readonly record struct Pending(string Folder, string Name, long Size, DateTime ModifiedUtc, FileHash? Hash);

    private readonly string _sourceRoot;
    private readonly string _archiveRoot;
    private readonly string _serial;
    private readonly IProgress<ArchiveCheckProgress>? _progress;
    private readonly CancellationToken _cancellationToken;
    private readonly FileHasher _hasher;
    private readonly ArchiveCheckResult _result = new();
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly Stopwatch _reading = new();
    private readonly Stopwatch _sinceReport = Stopwatch.StartNew();
    private readonly Stopwatch _sinceSave = Stopwatch.StartNew();

    private CollectionChecksums _sums = new();

    /// <summary>Содержимое, которое есть в архиве сейчас.</summary>
    private readonly HashSet<FileHash> _present = new();
    private readonly HashSet<long> _presentSizes = new();

    /// <summary>Файлы архива без известной суммы: добавленные вручную, перемещённые или изменённые.</summary>
    private readonly Dictionary<long, List<string>> _unlisted = new();

    private readonly List<Pending> _pending = new();
    private readonly List<(string? SourceFolder, string? ArchiveFolder, FileSum Sum)> _records = new();
    private HashSet<FileHash>? _everCollected;
    private string _title = "";
    private long _bytesDone;
    private long _bytesTotal;

    private ArchiveCheck(string sourceRoot, string serial, string archiveRoot,
        IProgress<ArchiveCheckProgress>? progress, CancellationToken cancellationToken)
    {
        _sourceRoot = sourceRoot;
        _serial = serial;
        _archiveRoot = archiveRoot;
        _progress = progress;
        _cancellationToken = cancellationToken;
        _hasher = new FileHasher(Advance, cancellationToken);
    }

    public static ArchiveCheckResult Run(string sourceRoot, string serial, string archiveRoot,
        IProgress<ArchiveCheckProgress>? progress, CancellationToken cancellationToken)
    {
        var check = new ArchiveCheck(sourceRoot, serial, archiveRoot, progress, cancellationToken);
        return KeepAwake(check.CheckAll);
    }

    private ArchiveCheckResult CheckAll()
    {
        try
        {
            Stage("Читаю список файлов архива…");
            _sums = CollectionChecksums.Load(_archiveRoot, _serial);
            ListArchive("");
            Stage("Читаю список файлов на диске…");
            ListSource("");

            _reading.Start();
            foreach (var file in _pending) Check(file);
            if (!Directory.Exists(_archiveRoot)) throw new StoppedException("Диск с архивом отключился.");
        }
        catch (OperationCanceledException)
        {
            _result.Canceled = true;
        }
        catch (StoppedException ex)
        {
            _result.StopReason = ex.Message;
        }
        finally
        {
            Save();
        }

        _result.Elapsed = _elapsed.Elapsed;
        Report(force: true);
        return _result;
    }

    // ------------------------------------------------------------------ списки

    private void ListArchive(string path)
    {
        if (!TryList(_archiveRoot, path, out var files, out var folders)) return;
        foreach (var file in files)
        {
            if (file.Name.EndsWith(CollectionCopier.PartSuffix, StringComparison.OrdinalIgnoreCase) ||
                (file.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            var filePath = Join(path, file.Name);
            if (_sums.Archive.TryGetValue(filePath, out var known) && known.Size == file.Length &&
                (known.ModifiedUtc - file.LastWriteTimeUtc).Duration() <= DateTolerance)
            {
                _present.Add(known.Hash);
                _presentSizes.Add(known.Size);
                continue;
            }

            if (!_unlisted.TryGetValue(file.Length, out var sameSize)) _unlisted[file.Length] = sameSize = new List<string>(1);
            sameSize.Add(filePath);
        }

        Report();
        foreach (var folder in folders)
        {
            if (folder.Name.Equals(DigiKamTrash, StringComparison.OrdinalIgnoreCase)) continue;
            if (path.Length == 0 && (folder.Name.Equals(CollectionJournal.FolderName, StringComparison.OrdinalIgnoreCase) ||
                                     folder.Name.Equals(DuplicatesFolder, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            ListArchive(Join(path, folder.Name));
        }
    }

    private void ListSource(string path)
    {
        if (!TryList(_sourceRoot, path, out var files, out var folders)) return;
        foreach (var file in files)
        {
            var size = file.Length;
            if (size == 0 || ServiceFiles.Contains(file.Name))
            {
                _result.Ignored++;
                continue;
            }

            _result.Files++;
            _result.Bytes += size;
            FileHash? hash = _sums.Source.TryGetValue(Join(path, file.Name), out var known) &&
                             known.Size == size && known.ModifiedUtc == file.LastWriteTimeUtc
                ? known.Hash
                : null;

            var pending = new Pending(path, file.Name, size, file.LastWriteTimeUtc, hash);
            if (hash is { } sum && _present.Contains(sum)) AddFound(pending);
            // Файла такого размера в архиве нет — читать незачем.
            else if (!_unlisted.ContainsKey(size) && (hash is not null || !_presentSizes.Contains(size))) AddMissing(pending, hash);
            else
            {
                _pending.Add(pending);
                if (hash is null) _bytesTotal += size;
            }
        }

        Report();
        foreach (var folder in folders) ListSource(Join(path, folder.Name));
    }

    private bool TryList(string root, string path, out List<FileInfo> files, out List<DirectoryInfo> folders)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var entries = new DirectoryInfo(LongPath(root, path)).EnumerateFileSystemInfos().ToList();
            files = entries.OfType<FileInfo>().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
            folders = entries.OfType<DirectoryInfo>()
                .Where(d => (d.Attributes & FileAttributes.ReparsePoint) == 0 && !ExcludedNames.Contains(d.Name))
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AddError(root == _archiveRoot ? _result.ArchiveErrors : _result.Errors, path, ex);
            files = new List<FileInfo>();
            folders = new List<DirectoryInfo>();
            return false;
        }
    }

    // ------------------------------------------------------------------ сверка

    private void Check(Pending file)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        var path = Join(file.Folder, file.Name);
        _title = "\\" + path;
        FileHash hash;
        if (file.Hash is { } known)
        {
            hash = known;
        }
        else
        {
            var done = _bytesDone;
            try
            {
                hash = _hasher.Hash(LongPath(_sourceRoot, path), fromDisk: false);
                AddRecord(file.Folder, null, new FileSum(file.Name, "", file.Size, file.ModifiedUtc, hash));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AddError(_result.Errors, path, ex);
                return;
            }
            finally
            {
                _bytesDone = done + file.Size;
            }
        }

        if (_present.Contains(hash) || FindUnlisted(file, hash)) AddFound(file);
        else AddMissing(file, hash);
        Report();
    }

    /// <summary>Ищет файл среди файлов архива с неизвестной суммой; каждый из них читается не больше одного раза.</summary>
    private bool FindUnlisted(Pending file, FileHash hash)
    {
        if (!_unlisted.TryGetValue(file.Size, out var candidates)) return false;
        while (candidates.Count > 0)
        {
            var index = candidates.FindIndex(c => Path.GetFileName(c).Equals(file.Name, StringComparison.OrdinalIgnoreCase));
            if (index < 0) index = candidates.Count - 1;
            var candidate = candidates[index];
            candidates[index] = candidates[^1];
            candidates.RemoveAt(candidates.Count - 1);

            _title = $"В архиве: {candidate}";
            _bytesTotal += file.Size;
            var done = _bytesDone;
            try
            {
                var info = new FileInfo(LongPath(_archiveRoot, candidate));
                var modified = info.LastWriteTimeUtc;
                var found = _hasher.Hash(info.FullName, fromDisk: true);
                var separator = candidate.LastIndexOf('\\');
                AddRecord(null, separator < 0 ? "" : candidate[..separator],
                    new FileSum("", candidate[(separator + 1)..], file.Size, modified, found));
                _present.Add(found);
                if (found == hash) return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AddError(_result.ArchiveErrors, candidate, ex);
            }
            finally
            {
                _bytesDone = done + file.Size;
            }
        }
        return false;
    }

    private void AddFound(Pending file)
    {
        _result.FilesFound++;
        _result.BytesFound += file.Size;
    }

    private void AddMissing(Pending file, FileHash? hash)
    {
        _everCollected ??= _sums.Archive.Values.Select(k => k.Hash).ToHashSet();
        _result.Missing.Add(new MissingFile(Join(file.Folder, file.Name), file.Size, hash is { } sum && _everCollected.Contains(sum)));
    }

    /// <summary>Запоминает ошибку и продолжает, но если пропал весь диск — останавливает проверку.</summary>
    private void AddError(List<string> errors, string path, Exception ex)
    {
        if (!Directory.Exists(_sourceRoot)) throw new StoppedException("Проверяемый диск отключился.");
        if (!Directory.Exists(_archiveRoot)) throw new StoppedException("Диск с архивом отключился.");
        errors.Add($"\\{path} — {Describe(ex)}");
    }

    // ---------------------------------------------------- прочитанное запоминается

    private void AddRecord(string? sourceFolder, string? archiveFolder, FileSum sum)
    {
        _records.Add((sourceFolder, archiveFolder, sum));
        if (_records.Count >= RecordsToSave || _sinceSave.Elapsed >= SaveInterval) Save();
    }

    private void Save()
    {
        _sinceSave.Restart();
        if (_records.Count == 0) return;
        var blocks = _records.GroupBy(r => (r.SourceFolder, r.ArchiveFolder)).Select(g =>
            new SumBlock(g.Key.SourceFolder is null ? "" : _serial, g.Key.SourceFolder ?? "", g.Key.ArchiveFolder,
                g.Select(r => r.Sum).ToList()));
        try
        {
            if (Directory.Exists(_archiveRoot)) CollectionChecksums.Append(_archiveRoot, blocks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // суммы только ускоряют следующую проверку, на итог этой они не влияют
        }
        _records.Clear();
    }

    private void Stage(string title)
    {
        _title = title;
        Report(force: true);
    }

    private void Advance(long bytes)
    {
        _bytesDone += bytes;
        Report();
    }

    private void Report(bool force = false)
    {
        if (!force && _sinceReport.ElapsedMilliseconds < 400) return;
        _sinceReport.Restart();
        _progress?.Report(new ArchiveCheckProgress(_title, Math.Min(_bytesDone, _bytesTotal), _bytesTotal,
            _result.FilesFound, _result.Missing.Count, _reading.Elapsed));
    }

    // ------------------------------------------------------------------- отчёт

    /// <summary>Чего нет в архиве — по строкам вкладки «Сбор архива», крупные сверху.</summary>
    public static List<MissingGroup> Group(CollectDisk disk, IEnumerable<MissingFile> missing)
    {
        var rows = disk.Units.ToDictionary(u => u.Key, StringComparer.OrdinalIgnoreCase);

        string TitleOf(string folder)
        {
            if (rows.TryGetValue(folder + "\\*", out var direct)) return direct.SourceText;
            for (var outer = folder; outer.Length > 0; outer = ParentOf(outer))
            {
                if (rows.TryGetValue(outer, out var row)) return row.SourceText;
            }
            // Папка появилась после сканирования, строки для неё нет.
            return folder.Length == 0 ? "\\ (файлы без подпапок)" : "\\" + folder.Split('\\')[0];
        }

        return missing.GroupBy(f => ParentOf(f.Path), StringComparer.OrdinalIgnoreCase)
            .GroupBy(g => TitleOf(g.Key), StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var files = g.SelectMany(f => f).OrderBy(f => f.Path, StringComparer.CurrentCultureIgnoreCase).ToList();
                return new MissingGroup(g.Key, files.Sum(f => f.Size), files);
            })
            .OrderByDescending(g => g.Bytes).ToList();
    }

    public static string SaveReport(string archiveRoot, string diskTitle, ArchiveCheckResult result, IEnumerable<MissingGroup> groups)
    {
        var file = Path.Combine(archiveRoot, CollectionJournal.FolderName,
            $"Проверка {CollectionCopier.SafeName(diskTitle)} {DateTime.Now:yyyy-MM-dd HH-mm-ss}.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var writer = new StreamWriter(file, false, new UTF8Encoding(true));
        writer.WriteLine($"Диск: {diskTitle}");
        writer.WriteLine($"Архив: {archiveRoot}");
        writer.WriteLine($"Проверен: {DateTime.Now:dd.MM.yyyy HH:mm}");
        writer.WriteLine();
        writer.WriteLine(result.AllFound ? "Всё есть в архиве." : "В архиве есть не всё.");
        writer.WriteLine($"Есть в архиве: файлов {Format.Number(result.FilesFound)}, {Format.Bytes(result.BytesFound)}");
        writer.WriteLine($"Нет в архиве: файлов {Format.Number(result.Missing.Count)}, {Format.Bytes(result.Missing.Sum(f => f.Size))}");
        writer.WriteLine($"Не удалось прочитать: {Format.Number(result.Errors.Count)}");
        writer.WriteLine($"Не учитывались служебные и пустые файлы: {Format.Number(result.Ignored)}");

        void Section(string title, IReadOnlyCollection<string> lines)
        {
            if (lines.Count == 0) return;
            writer.WriteLine();
            writer.WriteLine(title);
            foreach (var line in lines) writer.WriteLine("    " + line);
        }

        Section("НЕ УДАЛОСЬ ПРОЧИТАТЬ НА ДИСКЕ", result.Errors);
        Section("НЕ УДАЛОСЬ ПРОЧИТАТЬ В АРХИВЕ (эти файлы не засчитаны)", result.ArchiveErrors);
        foreach (var group in groups)
        {
            Section($"НЕТ В АРХИВЕ: {group.Title} — файлов {Format.Number(group.Files.Count)}, {Format.Bytes(group.Bytes)}",
                group.Files.Select(f => $"\\{f.Path}   {Format.Bytes(f.Size)}" +
                                        (f.WasCollected ? "   (был собран, но сейчас в архиве его нет)" : "")).ToList());
        }
        return file;
    }

    private static string ParentOf(string path)
    {
        var separator = path.LastIndexOf('\\');
        return separator < 0 ? "" : path[..separator];
    }
}
