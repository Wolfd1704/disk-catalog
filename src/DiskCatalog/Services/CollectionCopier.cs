using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using static DiskCatalog.Services.DiskFiles;

namespace DiskCatalog.Services;

public sealed record CollectProgress(
    string CurrentPath,
    long BytesDone,
    long BytesTotal,
    long FilesDone,
    long ErrorCount,
    TimeSpan Elapsed);

public sealed class CollectResult
{
    public long FilesCopied { get; set; }
    public long BytesCopied { get; set; }

    /// <summary>Файлы, которые уже лежали в архиве: содержимое сверено, повторно не копировались.</summary>
    public long FilesAlreadyThere { get; set; }

    /// <summary>В архиве был другой файл с тем же именем — новый записан рядом с номером в скобках.</summary>
    public long FilesRenamed { get; set; }

    /// <summary>Папки-копии, которые изменились после сканирования и поэтому скопированы.</summary>
    public long CopiesTaken { get; set; }

    public List<string> Errors { get; } = new();

    /// <summary>Почему копирование остановилось раньше времени: диск отключился или кончилось место.</summary>
    public string StopReason { get; set; } = "";
    public bool Canceled { get; set; }
    public TimeSpan Elapsed { get; set; }
}

/// <summary>
/// Копирует съёмки в архив. Каждый файл пишется под временным именем, затем читается с диска
/// заново и сверяется с оригиналом по SHA-256 и только после этого получает своё имя.
/// Исходные файлы открываются только на чтение; существующие файлы архива не перезаписываются.
/// </summary>
public sealed class CollectionCopier
{
    public const string UnsortedFolder = "_Разобрать";
    public const string PartSuffix = ".недокопировано";

    private const int CopyAttempts = 2;

    private readonly string _sourceRoot;
    private readonly string _archiveRoot;
    private readonly CollectionJournal _journal;
    private readonly IProgress<CollectProgress>? _progress;
    private readonly CancellationToken _cancellationToken;
    private readonly FileHasher _hasher;
    private readonly CollectResult _result = new();
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly Stopwatch _sinceReport = Stopwatch.StartNew();

    private CollectUnit _unit = new();
    private bool _takeCopies;
    private Dictionary<string, FolderNode> _listed = new();
    private readonly List<FileSum> _sums = new();
    private string _currentPath = "";
    private long _bytesTotal;
    private long _bytesProcessed; // копирование и проверка: каждый файл учитывается дважды
    private long _filesDone;

    private CollectionCopier(string sourceRoot, string archiveRoot, CollectionJournal journal,
        IProgress<CollectProgress>? progress, CancellationToken cancellationToken)
    {
        _sourceRoot = sourceRoot;
        _archiveRoot = archiveRoot;
        _journal = journal;
        _progress = progress;
        _cancellationToken = cancellationToken;
        _hasher = new FileHasher(Advance, cancellationToken);
    }

    public static CollectResult Run(string sourceRoot, string archiveRoot, IReadOnlyList<CollectUnit> units,
        CollectionJournal journal, IProgress<CollectProgress>? progress, CancellationToken cancellationToken)
    {
        var copier = new CollectionCopier(sourceRoot, archiveRoot, journal, progress, cancellationToken);
        return KeepAwake(() => copier.CopyAll(units));
    }

    /// <summary>Имя, с которым папка откроется в любой программе: без запретных знаков и точек с пробелами в конце.</summary>
    public static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).TrimEnd('.', ' ');
        return safe.Length == 0 ? CollectionPlanner.NoName : safe;
    }

    /// <summary>Свободно для записи в папке; работает и для сетевых папок. Null — узнать не удалось.</summary>
    public static long? FreeSpace(string folder) =>
        GetDiskFreeSpaceEx(folder.EndsWith('\\') ? folder : folder + "\\", out var free, out _, out _) ? (long)free : null;

    private CollectResult CopyAll(IReadOnlyList<CollectUnit> units)
    {
        _bytesTotal = units.Sum(u => u.PlannedBytes);
        try
        {
            foreach (var unit in units) CopyUnit(unit);
        }
        catch (OperationCanceledException)
        {
            _result.Canceled = true;
        }
        catch (StoppedException ex)
        {
            _result.StopReason = ex.Message;
        }
        _result.Elapsed = _elapsed.Elapsed;
        Report(force: true);
        return _result;
    }

    private void CopyUnit(CollectUnit unit)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        _unit = unit;
        _takeCopies = unit.IsCopy && unit.TakeCopy;
        _listed = new Dictionary<string, FolderNode>(StringComparer.OrdinalIgnoreCase);
        void List(FolderNode folder)
        {
            _listed[folder.Path] = folder;
            foreach (var child in folder.Children) List(child);
        }
        List(unit.Folder);

        var source = new DirectoryInfo(LongPath(_sourceRoot, unit.SourcePath));
        if (unit.IsCopy && !_takeCopies && (!source.Exists || IsUnchangedCopy(unit.SourcePath, source, unit.DirectOnly))) return;

        CopyFolder(unit.SourcePath, ChooseTarget(unit));
    }

    /// <summary>Относительный путь съёмки в архиве. Чужую папку с тем же именем не трогает: добавляет номер диска.</summary>
    private string ChooseTarget(CollectUnit unit)
    {
        var serial = unit.Volume.Serial;
        if (_journal.TargetOf(serial, unit.Key) is { } started) return started;

        var parent = unit.YearText.Length == 0 ? UnsortedFolder : unit.YearText;
        var name = SafeName(unit.Name.Trim());
        var disk = unit.Volume.DiskNo is > 0 ? "диск " + unit.Volume.DiskNo : SafeName(unit.Volume.LabelText + " " + serial);
        var target = parent + "\\" + name;
        for (var number = 1; Directory.Exists(LongPath(_archiveRoot, target)); number++)
        {
            target = parent + "\\" + (number == 1 ? $"{name} ({disk})" : $"{name} ({disk}, {number})");
        }

        try
        {
            Directory.CreateDirectory(LongPath(_archiveRoot, target));
            _journal.StartUnit(serial, unit.Volume.ReferenceText, unit.Key, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new StoppedException($"Не удалось записать в архив: {Describe(ex)}");
        }
        return target;
    }

    private void CopyFolder(string path, string target)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        var info = new DirectoryInfo(LongPath(_sourceRoot, path));
        List<FileInfo> files;
        List<DirectoryInfo> folders;
        try
        {
            var entries = info.EnumerateFileSystemInfos().ToList();
            files = entries.OfType<FileInfo>().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
            folders = entries.OfType<DirectoryInfo>()
                .Where(d => (d.Attributes & FileAttributes.ReparsePoint) == 0 && !ExcludedNames.Contains(d.Name))
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AddError(path, ex);
            return;
        }

        _listed.TryGetValue(path, out var listed);
        CopyFiles(path, target, files, listed);
        if (!_unit.DirectOnly)
        {
            foreach (var folder in folders)
            {
                var childPath = Join(path, folder.Name);
                if (IsUnchangedCopy(childPath, folder, directOnly: false)) continue;
                CopyFolder(childPath, target + "\\" + SafeName(folder.Name));
            }
        }

        try
        {
            var created = new DirectoryInfo(LongPath(_archiveRoot, target));
            if (created.Exists) created.LastWriteTimeUtc = info.LastWriteTimeUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // дата папки — удобство, а не содержимое
        }
    }

    /// <summary>Копию можно пропустить, только если на диске она всё ещё такая, какой её сравнивали.</summary>
    private bool IsUnchangedCopy(string path, DirectoryInfo folder, bool directOnly)
    {
        if (_takeCopies || !_listed.TryGetValue(path, out var listed) ||
            !(directOnly ? _unit.SkippedDirect : _unit.SkippedFolders).Contains(listed)) return false;

        long files = 0, bytes = 0, visibleFiles = 0, visibleBytes = 0;
        void Count(DirectoryInfo parent, bool parentHidden)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            foreach (var entry in parent.EnumerateFileSystemInfos())
            {
                var hidden = parentHidden || IsHidden(entry);
                if (entry is FileInfo file)
                {
                    files++;
                    bytes += file.Length;
                    if (hidden) continue;
                    visibleFiles++;
                    visibleBytes += file.Length;
                }
                else if (!directOnly && entry is DirectoryInfo child && (child.Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    Count(child, hidden);
                }
            }
        }

        try
        {
            Count(folder, false);
            if (directOnly ? IsListed(listed.FilesDirect, listed.DirectBytes) : IsListed(listed.FilesTotal, listed.SizeBytes)) return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // не прочиталась — пусть попробует скопироваться и попадёт в список ошибок
        }

        _result.CopiesTaken++;
        return false;

        bool IsListed(long listedFiles, long listedBytes) =>
            files == listedFiles && bytes == listedBytes || visibleFiles == listedFiles && visibleBytes == listedBytes;
    }

    private void CopyFiles(string path, string target, List<FileInfo> files, FolderNode? listed)
    {
        if (files.Count == 0) return;
        var serial = _unit.Volume.Serial;
        long bytes, visibleBytes;
        int visibleFiles;
        try
        {
            bytes = files.Sum(f => f.Length);
            var visible = files.Where(f => !IsHidden(f)).ToList();
            visibleFiles = visible.Count;
            visibleBytes = visible.Sum(f => f.Length);
        }
        catch (IOException ex)
        {
            AddError(path, ex);
            return;
        }

        if (_journal.IsCollected(serial, path, files.Count, bytes)) return;
        if (listed is not null)
        {
            var unchanged = files.Count == listed.FilesDirect && bytes == listed.DirectBytes ||
                            visibleFiles == listed.FilesDirect && visibleBytes == listed.DirectBytes;
            if (unchanged && _journal.IsCollected(serial, path, listed.FilesDirect, listed.DirectBytes)) return;
            if (unchanged && !_takeCopies && _unit.SkippedDirect.Contains(listed)) return;
        }

        try
        {
            Directory.CreateDirectory(LongPath(_archiveRoot, target));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AddError(path, ex);
            return;
        }

        var errors = _result.Errors.Count;
        _sums.Clear();
        foreach (var file in files)
        {
            var filePath = Join(path, file.Name);
            var processed = _bytesProcessed;
            _currentPath = filePath;
            try
            {
                CopyFile(file, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AddError(filePath, ex);
            }
            _bytesProcessed = processed + file.Length * 2;
            _filesDone++;
            Report();
        }

        try
        {
            if (_sums.Count > 0) CollectionChecksums.Append(_archiveRoot, [new SumBlock(serial, path, target, _sums)]);
            if (_result.Errors.Count > errors) return;
            _journal.AddFolder(serial, _unit.Volume.ReferenceText, path, target, files.Count, bytes,
                listed?.FilesDirect ?? visibleFiles, listed?.DirectBytes ?? visibleBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new StoppedException($"Не удалось записать журнал сбора: {Describe(ex)}");
        }
    }

    private void CopyFile(FileInfo source, string target)
    {
        var folder = LongPath(_archiveRoot, target);
        var name = SafeName(source.Name);
        var destination = Path.Combine(folder, name);
        FileHash? known = null;

        // Свой же файл, скопированный до остановки, узнаётся по содержимому; чужой не перезаписывается.
        for (var number = 2; File.Exists(destination); number++)
        {
            if (new FileInfo(destination).Length == source.Length)
            {
                known ??= _hasher.Hash(source.FullName, fromDisk: false);
                if (_hasher.Hash(destination, fromDisk: true) == known)
                {
                    _result.FilesAlreadyThere++;
                    AddSum(source, destination, known.Value);
                    return;
                }
            }
            destination = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)} ({number}){Path.GetExtension(name)}");
        }

        var part = Path.Combine(folder, name + PartSuffix);
        FileHash hash;
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                hash = CopyAndHash(source, part);
                if (_hasher.Hash(part, fromDisk: true) == hash) break;
                if (attempt == CopyAttempts)
                {
                    throw new IOException("копия не совпала с оригиналом. Проверьте диск с архивом и кабель");
                }
            }

            File.SetCreationTimeUtc(part, source.CreationTimeUtc);
            File.SetLastWriteTimeUtc(part, source.LastWriteTimeUtc);
            if (IsHidden(source)) File.SetAttributes(part, source.Attributes & (FileAttributes.Hidden | FileAttributes.System));
            File.Move(part, destination, overwrite: false);
        }
        catch
        {
            try { File.Delete(part); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }

        _result.FilesCopied++;
        _result.BytesCopied += source.Length;
        if (Path.GetFileName(destination) != name) _result.FilesRenamed++;
        AddSum(source, destination, hash);
    }

    private void AddSum(FileInfo source, string destination, FileHash hash) =>
        _sums.Add(new FileSum(source.Name, Path.GetFileName(destination), source.Length, source.LastWriteTimeUtc, hash));

    private FileHash CopyAndHash(FileInfo source, string destination)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var input = File.OpenHandle(source.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            FileOptions.SequentialScan);
        using var output = File.OpenHandle(destination, FileMode.Create, FileAccess.Write, FileShare.None,
            FileOptions.None, source.Length);
        long offset = 0;
        while (true)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var read = RandomAccess.Read(input, _hasher.Buffer.Span, offset);
            if (read == 0) break;
            var chunk = _hasher.Buffer.Span[..read];
            hash.AppendData(chunk);
            RandomAccess.Write(output, chunk, offset);
            offset += read;
            Advance(read);
        }
        RandomAccess.FlushToDisk(output);
        return FileHash.From(hash.GetHashAndReset());
    }

    private void Advance(long bytes)
    {
        _bytesProcessed += bytes;
        Report();
    }

    private void Report(bool force = false)
    {
        if (!force && _sinceReport.ElapsedMilliseconds < 400) return;
        _sinceReport.Restart();
        _progress?.Report(new CollectProgress(_currentPath, Math.Min(_bytesProcessed / 2, _bytesTotal), _bytesTotal,
            _filesDone, _result.Errors.Count, _elapsed.Elapsed));
    }

    /// <summary>Запоминает ошибку файла и продолжает, но если пропал весь диск или место — останавливает сбор.</summary>
    private void AddError(string path, Exception ex)
    {
        const int handleDiskFull = 39, diskFull = 112;
        if (!Directory.Exists(_sourceRoot)) throw new StoppedException("Диск, с которого идёт копирование, отключился.");
        if (!Directory.Exists(_archiveRoot)) throw new StoppedException("Диск с архивом отключился.");
        if ((ex.HResult & 0xFFFF) is handleDiskFull or diskFull) throw new StoppedException("На диске с архивом кончилось место.");
        _result.Errors.Add($"\\{path} — {Describe(ex)}");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string folder, out ulong freeForUser, out ulong total, out ulong free);
}
