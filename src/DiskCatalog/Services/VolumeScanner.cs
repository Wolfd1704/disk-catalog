using System.Diagnostics;
using System.IO;
using Microsoft.Data.Sqlite;

namespace DiskCatalog.Services;

/// <summary>
/// Обход дерева папок без индексации файлов. Для каждой папки сохраняется
/// накопительный размер, число файлов, число подпапок и дата изменения.
/// </summary>
public sealed class VolumeScanner
{
    private const int BatchSize = 4000;

    private static readonly HashSet<string> ExcludedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "$RECYCLE.BIN",
        "System Volume Information",
        "RECYCLER"
    };

    private readonly CatalogDatabase _db;

    public VolumeScanner(CatalogDatabase db) => _db = db;

    public ScanResult Scan(string rootPath, long scanId, long volumeId, ScanOptions options,
        IProgress<ScanProgress>? progress, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        var result = new ScanResult();
        var prefixedRoot = ToLongPath(rootPath);
        var displayRoot = rootPath.TrimEnd('\\');

        using var connection = _db.Open();
        Execute(connection, "PRAGMA cache_size = -262144; PRAGMA temp_store = MEMORY;");

        long nextId;
        using (var idCommand = connection.CreateCommand())
        {
            idCommand.CommandText = "SELECT IFNULL(MAX(id), 0) + 1 FROM folders;";
            nextId = Convert.ToInt64(idCommand.ExecuteScalar());
        }

        var transaction = connection.BeginTransaction();
        using var insert = CreateInsertCommand(connection, transaction);
        var pendingRows = 0;
        var foldersInserted = 0L;
        var scannedBytes = 0L;
        var lastReport = Stopwatch.StartNew();

        void CommitBatch()
        {
            if (pendingRows == 0) return;
            transaction.Commit();
            transaction.Dispose();
            transaction = connection.BeginTransaction();
            insert.Transaction = transaction;
            pendingRows = 0;
        }

        void InsertRow(Frame frame, long filesTotal)
        {
            var parameters = insert.Parameters;
            parameters["$id"].Value = frame.Id;
            parameters["$scan"].Value = scanId;
            parameters["$volume"].Value = volumeId;
            parameters["$parent"].Value = frame.Parent?.Id ?? (object)DBNull.Value;
            parameters["$name"].Value = frame.Name;
            parameters["$nameNorm"].Value = TextNorm.Normalize(frame.Name);
            parameters["$path"].Value = frame.Path;
            parameters["$pathNorm"].Value = TextNorm.Normalize(frame.Path);
            parameters["$depth"].Value = (long)frame.Depth;
            parameters["$size"].Value = frame.SizeTotal;
            parameters["$filesDirect"].Value = frame.FilesDirect;
            parameters["$filesTotal"].Value = filesTotal;
            parameters["$dirsDirect"].Value = frame.DirsDirect;
            parameters["$dirsTotal"].Value = frame.DirsTotal;
            parameters["$modified"].Value = frame.ModifiedMs;
            insert.ExecuteNonQuery();

            pendingRows++;
            if (pendingRows >= BatchSize) CommitBatch();
        }

        var stack = new Stack<Frame>(256);
        try
        {
            Frame rootFrame;
            try
            {
                var rootInfo = new DirectoryInfo(prefixedRoot);
                rootFrame = CreateFrame(rootInfo, "", "", null, 0, nextId++);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                throw new IOException($"Не удалось открыть корень диска {rootPath}: {ex.Message}", ex);
            }

            stack.Push(rootFrame);

            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var frame = stack.Peek();
                bool hasNext;
                try
                {
                    hasNext = frame.Items is not null && frame.Items.MoveNext();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    result.ErrorCount++;
                    frame.Items?.Dispose();
                    frame.Items = null;
                    hasNext = false;
                }

                if (hasNext)
                {
                    var entry = frame.Items!.Current;
                    FileAttributes attributes;
                    try
                    {
                        attributes = entry.Attributes;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        result.ErrorCount++;
                        continue;
                    }

                    var isDirectory = (attributes & FileAttributes.Directory) != 0;
                    var isReparse = (attributes & FileAttributes.ReparsePoint) != 0;

                    if (options.SkipHiddenSystem &&
                        (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                    {
                        continue;
                    }

                    if (options.SkipReparse && isReparse) continue;

                    if (isDirectory)
                    {
                        if (ExcludedNames.Contains(entry.Name)) continue;

                        var childPath = frame.Path.Length == 0
                            ? entry.Name
                            : frame.Path + "\\" + entry.Name;

                        Frame child;
                        try
                        {
                            child = CreateFrame((DirectoryInfo)entry, entry.Name, childPath, frame,
                                frame.Depth + 1, nextId++);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            result.ErrorCount++;
                            continue;
                        }

                        frame.DirsDirect++;
                        frame.DirsTotal++;
                        stack.Push(child);
                    }
                    else
                    {
                        long length = 0;
                        try
                        {
                            length = ((FileInfo)entry).Length;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            result.ErrorCount++;
                        }

                        frame.SizeTotal += length;
                        frame.FilesDirect++;
                        result.FileCount++;
                        scannedBytes += length;
                    }
                }
                else
                {
                    stack.Pop();
                    var filesTotal = frame.FilesDirect + frame.FilesTotal;
                    InsertRow(frame, filesTotal);
                    if (frame.Depth > 0) foldersInserted++;
                    frame.Items?.Dispose();
                    frame.Items = null;

                    if (frame.Parent is not null)
                    {
                        frame.Parent.SizeTotal += frame.SizeTotal;
                        frame.Parent.FilesTotal += filesTotal;
                        frame.Parent.DirsTotal += frame.DirsTotal;
                    }
                    else
                    {
                        result.TotalBytes = frame.SizeTotal;
                    }
                }

                if (lastReport.ElapsedMilliseconds >= 400)
                {
                    lastReport.Restart();
                    var current = stack.Count > 0 ? stack.Peek() : null;
                    var currentPath = current is null
                        ? displayRoot
                        : displayRoot + "\\" + current.Path;
                    progress?.Report(new ScanProgress(
                        currentPath,
                        foldersInserted,
                        result.FileCount,
                        scannedBytes,
                        result.ErrorCount,
                        stopwatch.Elapsed));
                }
            }

            CommitBatch();
            result.FolderCount = foldersInserted;
            result.Elapsed = stopwatch.Elapsed;
            progress?.Report(new ScanProgress(
                displayRoot,
                result.FolderCount,
                result.FileCount,
                result.TotalBytes,
                result.ErrorCount,
                stopwatch.Elapsed));
            return result;
        }
        finally
        {
            insert.Dispose();
            transaction.Dispose();
        }
    }

    private static Frame CreateFrame(DirectoryInfo info, string name, string path, Frame? parent, int depth, long id)
    {
        long modified = 0;
        try
        {
            modified = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
        }
        catch
        {
            // дата недоступна
        }

        IEnumerator<FileSystemInfo>? items = null;
        try
        {
            items = info.EnumerateFileSystemInfos().GetEnumerator();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // папку учтём, содержимое пропустим
        }

        return new Frame
        {
            Id = id,
            Name = name,
            Path = path,
            Parent = parent,
            Depth = depth,
            ModifiedMs = modified,
            Items = items
        };
    }

    private static SqliteCommand CreateInsertCommand(SqliteConnection connection, SqliteTransaction transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO folders(
                id, scan_id, volume_id, parent_id, name, name_norm, path, path_norm,
                depth, size_bytes, files_direct, files_total, dirs_direct, dirs_total, modified_utc)
            VALUES(
                $id, $scan, $volume, $parent, $name, $nameNorm, $path, $pathNorm,
                $depth, $size, $filesDirect, $filesTotal, $dirsDirect, $dirsTotal, $modified);
            """;
        foreach (var name in new[] { "$id", "$scan", "$volume", "$parent", "$depth", "$size",
                     "$filesDirect", "$filesTotal", "$dirsDirect", "$dirsTotal", "$modified" })
        {
            command.Parameters.Add(new SqliteParameter(name, SqliteType.Integer));
        }
        foreach (var name in new[] { "$name", "$nameNorm", "$path", "$pathNorm" })
        {
            command.Parameters.Add(new SqliteParameter(name, SqliteType.Text));
        }
        return command;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string ToLongPath(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : @"\\?\" + path;

    private sealed class Frame
    {
        public long Id;
        public string Name = "";
        public string Path = "";
        public Frame? Parent;
        public int Depth;
        public long ModifiedMs;
        public IEnumerator<FileSystemInfo>? Items;

        public long SizeTotal;
        public long FilesDirect;
        public long FilesTotal;
        public long DirsDirect;
        public long DirsTotal;
    }
}
