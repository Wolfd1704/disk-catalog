using System.IO;
using DiskCatalog.Models;
using Microsoft.Data.Sqlite;

namespace DiskCatalog.Services;

public enum SearchMode
{
    Contains,
    StartsWith,
    Exact,
    Path
}

/// <summary>
/// Хранилище каталога: диски, слепки и папки.
/// Поиск всегда идёт только по актуальному (последнему успешному) слепку каждого диска.
/// </summary>
public sealed class CatalogDatabase
{
    private readonly string _connectionString;

    public CatalogDatabase(string databasePath)
    {
        Path = databasePath;
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = true,
            Cache = SqliteCacheMode.Default
        };
        _connectionString = builder.ToString();
    }

    public string Path { get; }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        Execute(connection,
            "PRAGMA foreign_keys = ON;" +
            "PRAGMA busy_timeout = 15000;" +
            "PRAGMA synchronous = NORMAL;");
        return connection;
    }

    public void Initialize()
    {
        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        using var connection = Open();
        Execute(connection,
            "PRAGMA journal_mode = WAL;" +
            "PRAGMA synchronous = NORMAL;" +
            "PRAGMA temp_store = MEMORY;");

        Execute(connection, """
            CREATE TABLE IF NOT EXISTS volumes (
                id            INTEGER PRIMARY KEY,
                serial        TEXT    NOT NULL UNIQUE,
                label         TEXT    NOT NULL DEFAULT '',
                fs            TEXT    NOT NULL DEFAULT '',
                size_bytes    INTEGER NOT NULL DEFAULT 0,
                first_seen_utc INTEGER NOT NULL,
                last_seen_utc  INTEGER NOT NULL,
                last_scan_id   INTEGER,
                last_scan_utc  INTEGER,
                folder_count   INTEGER NOT NULL DEFAULT 0,
                file_count    INTEGER NOT NULL DEFAULT 0,
                total_bytes   INTEGER NOT NULL DEFAULT 0,
                disk_no       INTEGER,
                description   TEXT    NOT NULL DEFAULT '',
                comment       TEXT    NOT NULL DEFAULT ''
            );

            CREATE TABLE IF NOT EXISTS scans (
                id           INTEGER PRIMARY KEY,
                volume_id    INTEGER NOT NULL REFERENCES volumes(id) ON DELETE CASCADE,
                started_utc  INTEGER NOT NULL,
                finished_utc INTEGER,
                status       TEXT    NOT NULL,
                folder_count INTEGER NOT NULL DEFAULT 0,
                file_count   INTEGER NOT NULL DEFAULT 0,
                total_bytes  INTEGER NOT NULL DEFAULT 0,
                error        TEXT
            );

            CREATE TABLE IF NOT EXISTS folders (
                id            INTEGER PRIMARY KEY,
                scan_id       INTEGER NOT NULL REFERENCES scans(id) ON DELETE CASCADE,
                volume_id     INTEGER NOT NULL,
                parent_id     INTEGER,
                name          TEXT    NOT NULL,
                name_norm     TEXT    NOT NULL,
                path          TEXT    NOT NULL,
                path_norm     TEXT    NOT NULL,
                depth         INTEGER NOT NULL,
                size_bytes    INTEGER NOT NULL,
                files_direct  INTEGER NOT NULL,
                files_total   INTEGER NOT NULL,
                dirs_direct   INTEGER NOT NULL,
                dirs_total    INTEGER NOT NULL,
                modified_utc  INTEGER NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_folders_scan ON folders(scan_id);
            CREATE INDEX IF NOT EXISTS ix_folders_name ON folders(name_norm);
            """);

        // Миграция баз версии 1: ручные поля диска.
        EnsureColumn(connection, "volumes", "disk_no", "INTEGER");
        EnsureColumn(connection, "volumes", "description", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "volumes", "comment", "TEXT NOT NULL DEFAULT ''");

        Execute(connection,
            "CREATE UNIQUE INDEX IF NOT EXISTS ix_volumes_disk_no " +
            "ON volumes(disk_no) WHERE disk_no IS NOT NULL;" +
            "PRAGMA user_version = 2;");
        CleanupInactiveScans(connection);
    }

    private static void EnsureColumn(SqliteConnection connection, string table, string column, string definition)
    {
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"PRAGMA table_info({table});";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
        }

        Execute(connection, $"ALTER TABLE {table} ADD COLUMN {column} {definition};");
    }

    /// <summary>Удаляет незавершённые/брошенные слепки, оставшиеся после аварийного закрытия.</summary>
    private static void CleanupInactiveScans(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM folders
            WHERE scan_id IN (
                SELECT id FROM scans
                WHERE id NOT IN (SELECT last_scan_id FROM volumes WHERE last_scan_id IS NOT NULL)
            );

            DELETE FROM scans
            WHERE id NOT IN (SELECT last_scan_id FROM volumes WHERE last_scan_id IS NOT NULL);
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public long UpsertVolume(DriveRow drive)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO volumes(serial, label, fs, size_bytes, first_seen_utc, last_seen_utc)
            VALUES($serial, $label, $fs, $size, $now, $now)
            ON CONFLICT(serial) DO UPDATE SET
                label = excluded.label,
                fs = excluded.fs,
                size_bytes = excluded.size_bytes,
                last_seen_utc = excluded.last_seen_utc
            RETURNING id;
            """;
        command.Parameters.AddWithValue("$serial", drive.Serial);
        command.Parameters.AddWithValue("$label", drive.Label);
        command.Parameters.AddWithValue("$fs", drive.Fs);
        command.Parameters.AddWithValue("$size", drive.TotalSize);
        command.Parameters.AddWithValue("$now", NowMs());
        return Convert.ToInt64(command.ExecuteScalar());
    }

    public VolumeRow? GetVolumeBySerial(string serial)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, label, serial, fs, size_bytes, IFNULL(last_scan_utc, 0),
                   folder_count, file_count, total_bytes,
                   disk_no, description, comment
            FROM volumes WHERE serial = $serial;
            """;
        command.Parameters.AddWithValue("$serial", serial);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return ReadVolume(reader);
    }

    public Dictionary<string, VolumeStatus> GetVolumeStatuses()
    {
        var result = new Dictionary<string, VolumeStatus>(StringComparer.OrdinalIgnoreCase);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT serial, IFNULL(last_scan_utc, 0), folder_count
            FROM volumes WHERE last_scan_id IS NOT NULL;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result[reader.GetString(0)] = new VolumeStatus(reader.GetInt64(1), reader.GetInt64(2));
        }
        return result;
    }

    public List<VolumeRow> ListVolumes()
    {
        var result = new List<VolumeRow>();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, label, serial, fs, size_bytes, IFNULL(last_scan_utc, 0),
                   folder_count, file_count, total_bytes,
                   disk_no, description, comment
            FROM volumes
            WHERE last_scan_id IS NOT NULL
            ORDER BY CASE WHEN disk_no IS NULL THEN 1 ELSE 0 END, disk_no,
                     label COLLATE NOCASE, serial;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(ReadVolume(reader));
        return result;
    }

    private static VolumeRow ReadVolume(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        Label = reader.GetString(1),
        Serial = reader.GetString(2),
        Fs = reader.GetString(3),
        SizeBytes = reader.GetInt64(4),
        LastScanMs = reader.GetInt64(5),
        FolderCount = reader.GetInt64(6),
        FileCount = reader.GetInt64(7),
        TotalBytes = reader.GetInt64(8),
        DiskNo = reader.IsDBNull(9) ? null : reader.GetInt32(9),
        Description = reader.IsDBNull(10) ? "" : reader.GetString(10),
        Comment = reader.IsDBNull(11) ? "" : reader.GetString(11)
    };

    /// <summary>Возвращает название диска, которому уже присвоен номер, или null, если номер свободен.</summary>
    public string? GetDiskNumberOwner(int diskNumber, long excludeVolumeId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT label, description FROM volumes
            WHERE disk_no = $no AND id <> $id
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$no", diskNumber);
        command.Parameters.AddWithValue("$id", excludeVolumeId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;

        var label = reader.GetString(0);
        var description = reader.GetString(1);
        if (!string.IsNullOrWhiteSpace(description)) return description;
        return string.IsNullOrWhiteSpace(label) ? "Без метки" : label;
    }

    /// <summary>Сохраняет ручные поля диска. Проверяет уникальность номера.</summary>
    public void UpdateVolumeDetails(long volumeId, int? diskNo, string description, string comment)
    {
        if (diskNo is <= 0) diskNo = null;
        var cleanDescription = Shorten(description, 50);
        var cleanComment = Shorten(comment, 200);

        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        if (diskNo is not null)
        {
            using var check = connection.CreateCommand();
            check.Transaction = transaction;
            check.CommandText = "SELECT COUNT(*) FROM volumes WHERE disk_no = $no AND id <> $id;";
            check.Parameters.AddWithValue("$no", diskNo.Value);
            check.Parameters.AddWithValue("$id", volumeId);
            if (Convert.ToInt64(check.ExecuteScalar()) > 0)
            {
                throw new InvalidOperationException(
                    $"Номер {diskNo.Value} уже присвоен другому диску. Выберите другой номер.");
            }
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE volumes
            SET disk_no = $no, description = $description, comment = $comment
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$no", (object?)diskNo ?? DBNull.Value);
        command.Parameters.AddWithValue("$description", cleanDescription);
        command.Parameters.AddWithValue("$comment", cleanComment);
        command.Parameters.AddWithValue("$id", volumeId);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <summary>Присваивает свободные номера всем дискам без номера. Возвращает число назначений.</summary>
    public int AssignMissingNumbers()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        var used = new HashSet<int>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT disk_no FROM volumes WHERE disk_no IS NOT NULL;";
            using var reader = command.ExecuteReader();
            while (reader.Read()) used.Add(reader.GetInt32(0));
        }

        var blanks = new List<long>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT id FROM volumes
                WHERE disk_no IS NULL AND last_scan_id IS NOT NULL
                ORDER BY IFNULL(last_scan_utc, 0), id;
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read()) blanks.Add(reader.GetInt64(0));
        }

        var assigned = 0;
        foreach (var id in blanks)
        {
            var number = NextFreeNumber(used);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE volumes SET disk_no = $no WHERE id = $id;";
            command.Parameters.AddWithValue("$no", number);
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
            assigned++;
        }

        transaction.Commit();
        return assigned;
    }

    /// <summary>Сохраняет копию базы в отдельный файл (безопасно, через SQLite backup).</summary>
    public void BackupTo(string destinationPath)
    {
        var destination = System.IO.Path.GetFullPath(destinationPath);
        if (string.Equals(destination, System.IO.Path.GetFullPath(Path), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Нельзя сохранить копию поверх открытой базы.");
        }

        var directory = System.IO.Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        // Старые служебные файлы рядом с копией могут помешать открытию.
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var sidecar = destination + suffix;
            if (File.Exists(sidecar)) File.Delete(sidecar);
        }

        using var source = Open();
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = destination,
            Pooling = false
        };
        using var target = new SqliteConnection(builder.ToString());
        target.Open();
        source.BackupDatabase(target);
        target.Close();
    }

    /// <summary>
    /// Объединяет каталог из другого файла базы. Диски сопоставляются по серийному номеру.
    /// Более новый слепок заменяет старый, ручные поля не затираются, пустые номера заполняются.
    /// </summary>
    public ImportResult ImportFrom(string sourcePath)
    {
        var source = System.IO.Path.GetFullPath(sourcePath);
        if (!File.Exists(source))
        {
            throw new FileNotFoundException("Файл базы для импорта не найден.", source);
        }

        if (string.Equals(source, System.IO.Path.GetFullPath(Path), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Нельзя импортировать базу саму в себя. Выберите файл с другого компьютера.");
        }

        var result = new ImportResult();
        using var connection = Open();

        try { Execute(connection, "DETACH DATABASE src;"); } catch { }
        try
        {
            using (var attach = connection.CreateCommand())
            {
                attach.CommandText = "ATTACH DATABASE $path AS src;";
                attach.Parameters.AddWithValue("$path", source);
                attach.ExecuteNonQuery();
            }
        }
        catch (SqliteException ex)
        {
            throw new InvalidOperationException(
                "Не удалось открыть файл базы. Возможно, он повреждён или занят другой программой.\n\n" + ex.Message, ex);
        }

        try
        {
            ValidateSourceSchema(connection);

            var hasDiskNo = SourceHasColumn(connection, "volumes", "disk_no");
            var hasDescription = SourceHasColumn(connection, "volumes", "description");
            var hasComment = SourceHasColumn(connection, "volumes", "comment");

            var sourceVolumes = ReadSourceVolumes(connection, hasDiskNo, hasDescription, hasComment);

            long sourceWithScan;
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT COUNT(*) FROM src.volumes WHERE last_scan_id IS NOT NULL;";
                sourceWithScan = Convert.ToInt64(command.ExecuteScalar());
            }
            if (sourceWithScan > sourceVolumes.Count)
            {
                result.Skipped += (int)(sourceWithScan - sourceVolumes.Count);
            }

            using var transaction = connection.BeginTransaction();

            var offset = GetMaxFolderId(connection, transaction);
            var states = LoadMainStates(connection, transaction);
            var usedNumbers = new HashSet<int>(
                states.Values.Where(s => s.DiskNo is not null).Select(s => s.DiskNo!.Value));
            var touched = new List<MainVolumeState>();

            foreach (var volume in sourceVolumes)
            {
                if (!states.TryGetValue(volume.Serial, out var state))
                {
                    var number = volume.DiskNo is > 0 && !usedNumbers.Contains(volume.DiskNo.Value)
                        ? volume.DiskNo
                        : null;
                    if (number is not null) usedNumbers.Add(number.Value);

                    var id = InsertVolume(connection, transaction, volume, number);
                    state = new MainVolumeState
                    {
                        Id = id,
                        DiskNo = number,
                        Description = volume.Description,
                        Comment = volume.Comment
                    };
                    states[volume.Serial] = state;

                    CopySnapshot(connection, transaction, volume, id, offset);
                    state.HasScan = true;
                    state.LastScanUtc = volume.LastScanUtc;

                    result.Added++;
                }
                else
                {
                    var description = state.Description.Length == 0 ? volume.Description : state.Description;
                    var comment = state.Comment.Length == 0 ? volume.Comment : state.Comment;
                    var number = state.DiskNo;
                    if (number is null && volume.DiskNo is > 0 && !usedNumbers.Contains(volume.DiskNo.Value))
                    {
                        number = volume.DiskNo;
                        usedNumbers.Add(number.Value);
                    }

                    if (!string.Equals(description, state.Description, StringComparison.Ordinal) ||
                        !string.Equals(comment, state.Comment, StringComparison.Ordinal) ||
                        number != state.DiskNo)
                    {
                        UpdateMetadata(connection, transaction, state.Id, number, description, comment);
                        state.Description = description;
                        state.Comment = comment;
                        state.DiskNo = number;
                    }

                    if (state.HasScan && state.LastScanUtc >= volume.LastScanUtc)
                    {
                        result.Skipped++;
                    }
                    else
                    {
                        CopySnapshot(connection, transaction, volume, state.Id, offset);
                        state.HasScan = true;
                        state.LastScanUtc = volume.LastScanUtc;
                        result.Updated++;
                    }
                }

                touched.Add(state);
            }

            // Диски, пришедшие из другого каталога, но оставшиеся без номера, нумеруем автоматически.
            foreach (var state in touched.DistinctBy(s => s.Id))
            {
                if (state.DiskNo is not null) continue;
                var number = NextFreeNumber(usedNumbers);
                UpdateDiskNumber(connection, transaction, state.Id, number);
                state.DiskNo = number;
                result.NumbersAssigned++;
            }

            transaction.Commit();
        }
        finally
        {
            try { Execute(connection, "DETACH DATABASE src;"); } catch { }
        }

        TryCheckpoint(connection);
        return result;
    }

    private static void ValidateSourceSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM src.sqlite_master
            WHERE type = 'table' AND name IN ('volumes', 'scans', 'folders');
            """;
        if (Convert.ToInt64(command.ExecuteScalar()) < 3)
        {
            throw new InvalidOperationException(
                "Выбранный файл не похож на базу «Каталогизатора дисков»: в нём нет нужных таблиц.");
        }
    }

    private static bool SourceHasColumn(SqliteConnection connection, string table, string column)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA src.table_info({table});";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static List<SourceVolume> ReadSourceVolumes(SqliteConnection connection,
        bool hasDiskNo, bool hasDescription, bool hasComment)
    {
        var diskExpr = hasDiskNo ? "sv.disk_no" : "NULL";
        var descriptionExpr = hasDescription ? "sv.description" : "''";
        var commentExpr = hasComment ? "sv.comment" : "''";

        var volumes = new List<SourceVolume>();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT sv.id, sv.serial, sv.label, sv.fs, sv.size_bytes,
                   sv.first_seen_utc, sv.last_seen_utc, sv.last_scan_id,
                   IFNULL(sv.last_scan_utc, 0), sv.folder_count, sv.file_count, sv.total_bytes,
                   {diskExpr}, {descriptionExpr}, {commentExpr},
                   ss.started_utc,
                   IFNULL(ss.finished_utc, IFNULL(sv.last_scan_utc, ss.started_utc)),
                   ss.folder_count, ss.file_count, ss.total_bytes
            FROM src.volumes sv
            JOIN src.scans ss ON ss.id = sv.last_scan_id AND ss.status = 'ok'
            WHERE sv.last_scan_id IS NOT NULL AND sv.serial <> ''
            ORDER BY sv.id;
            """;

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            volumes.Add(new SourceVolume(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt64(4),
                reader.GetInt64(5),
                reader.GetInt64(6),
                reader.GetInt64(7),
                reader.GetInt64(8),
                reader.GetInt64(9),
                reader.GetInt64(10),
                reader.GetInt64(11),
                reader.IsDBNull(12) ? null : (int)reader.GetInt64(12),
                reader.IsDBNull(13) ? "" : Shorten(reader.GetString(13), 50),
                reader.IsDBNull(14) ? "" : Shorten(reader.GetString(14), 200),
                reader.GetInt64(15),
                reader.GetInt64(16),
                reader.GetInt64(17),
                reader.GetInt64(18),
                reader.GetInt64(19)));
        }

        return volumes;
    }

    private static long GetMaxFolderId(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT IFNULL(MAX(id), 0) FROM folders;";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static Dictionary<string, MainVolumeState> LoadMainStates(
        SqliteConnection connection, SqliteTransaction transaction)
    {
        var states = new Dictionary<string, MainVolumeState>(StringComparer.OrdinalIgnoreCase);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id, serial, IFNULL(last_scan_utc, 0),
                   CASE WHEN last_scan_id IS NULL THEN 0 ELSE 1 END,
                   disk_no, description, comment
            FROM volumes;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            states[reader.GetString(1)] = new MainVolumeState
            {
                Id = reader.GetInt64(0),
                LastScanUtc = reader.GetInt64(2),
                HasScan = reader.GetInt64(3) != 0,
                DiskNo = reader.IsDBNull(4) ? null : reader.GetInt32(4),
                Description = reader.IsDBNull(5) ? "" : reader.GetString(5),
                Comment = reader.IsDBNull(6) ? "" : reader.GetString(6)
            };
        }
        return states;
    }

    private static long InsertVolume(SqliteConnection connection, SqliteTransaction transaction,
        SourceVolume volume, int? diskNo)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO volumes(serial, label, fs, size_bytes, first_seen_utc, last_seen_utc,
                                disk_no, description, comment)
            VALUES($serial, $label, $fs, $size, $firstSeen, $lastSeen,
                   $no, $description, $comment)
            RETURNING id;
            """;
        command.Parameters.AddWithValue("$serial", volume.Serial);
        command.Parameters.AddWithValue("$label", volume.Label);
        command.Parameters.AddWithValue("$fs", volume.Fs);
        command.Parameters.AddWithValue("$size", volume.SizeBytes);
        command.Parameters.AddWithValue("$firstSeen", volume.FirstSeenUtc);
        command.Parameters.AddWithValue("$lastSeen", volume.LastSeenUtc);
        command.Parameters.AddWithValue("$no", (object?)diskNo ?? DBNull.Value);
        command.Parameters.AddWithValue("$description", volume.Description);
        command.Parameters.AddWithValue("$comment", volume.Comment);
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static void UpdateMetadata(SqliteConnection connection, SqliteTransaction transaction,
        long volumeId, int? diskNo, string description, string comment)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE volumes
            SET disk_no = $no, description = $description, comment = $comment
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$no", (object?)diskNo ?? DBNull.Value);
        command.Parameters.AddWithValue("$description", description);
        command.Parameters.AddWithValue("$comment", comment);
        command.Parameters.AddWithValue("$id", volumeId);
        command.ExecuteNonQuery();
    }

    private static void UpdateDiskNumber(SqliteConnection connection, SqliteTransaction transaction,
        long volumeId, int number)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE volumes SET disk_no = $no WHERE id = $id;";
        command.Parameters.AddWithValue("$no", number);
        command.Parameters.AddWithValue("$id", volumeId);
        command.ExecuteNonQuery();
    }

    private static void CopySnapshot(SqliteConnection connection, SqliteTransaction transaction,
        SourceVolume volume, long volumeId, long folderIdOffset)
    {
        long scanId;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO scans(volume_id, started_utc, finished_utc, status,
                                  folder_count, file_count, total_bytes, error)
                VALUES($volume, $started, $finished, 'ok', $folders, $files, $bytes, NULL)
                RETURNING id;
                """;
            command.Parameters.AddWithValue("$volume", volumeId);
            command.Parameters.AddWithValue("$started", volume.ScanStartedUtc);
            command.Parameters.AddWithValue("$finished", volume.ScanFinishedUtc);
            command.Parameters.AddWithValue("$folders", volume.ScanFolderCount);
            command.Parameters.AddWithValue("$files", volume.ScanFileCount);
            command.Parameters.AddWithValue("$bytes", volume.ScanTotalBytes);
            scanId = Convert.ToInt64(command.ExecuteScalar());
        }

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO folders(id, scan_id, volume_id, parent_id, name, name_norm,
                                    path, path_norm, depth, size_bytes, files_direct,
                                    files_total, dirs_direct, dirs_total, modified_utc)
                SELECT f.id + $offset, $scan, $volume,
                       CASE WHEN f.parent_id IS NULL THEN NULL ELSE f.parent_id + $offset END,
                       f.name, f.name_norm, f.path, f.path_norm, f.depth, f.size_bytes,
                       f.files_direct, f.files_total, f.dirs_direct, f.dirs_total, f.modified_utc
                FROM src.folders f
                WHERE f.scan_id = $sourceScan;
                """;
            command.Parameters.AddWithValue("$offset", folderIdOffset);
            command.Parameters.AddWithValue("$scan", scanId);
            command.Parameters.AddWithValue("$volume", volumeId);
            command.Parameters.AddWithValue("$sourceScan", volume.LastScanId);
            command.ExecuteNonQuery();
        }

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE volumes SET
                    label = CASE WHEN $label <> '' THEN $label ELSE label END,
                    fs = CASE WHEN $fs <> '' THEN $fs ELSE fs END,
                    size_bytes = CASE WHEN $size > 0 THEN $size ELSE size_bytes END,
                    last_seen_utc = MAX(last_seen_utc, $lastSeen),
                    last_scan_id = $scan,
                    last_scan_utc = $scanUtc,
                    folder_count = $folders,
                    file_count = $files,
                    total_bytes = $bytes
                WHERE id = $id;
                """;
            command.Parameters.AddWithValue("$label", volume.Label);
            command.Parameters.AddWithValue("$fs", volume.Fs);
            command.Parameters.AddWithValue("$size", volume.SizeBytes);
            command.Parameters.AddWithValue("$lastSeen", volume.LastSeenUtc);
            command.Parameters.AddWithValue("$scan", scanId);
            command.Parameters.AddWithValue("$scanUtc", volume.LastScanUtc);
            command.Parameters.AddWithValue("$folders", volume.FolderCount);
            command.Parameters.AddWithValue("$files", volume.FileCount);
            command.Parameters.AddWithValue("$bytes", volume.TotalBytes);
            command.Parameters.AddWithValue("$id", volumeId);
            command.ExecuteNonQuery();
        }

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM folders WHERE volume_id = $id AND scan_id <> $scan;
                DELETE FROM scans WHERE volume_id = $id AND id <> $scan;
                """;
            command.Parameters.AddWithValue("$id", volumeId);
            command.Parameters.AddWithValue("$scan", scanId);
            command.ExecuteNonQuery();
        }
    }

    private static int NextFreeNumber(HashSet<int> used)
    {
        var number = 1;
        while (used.Contains(number)) number++;
        used.Add(number);
        return number;
    }

    private static string Shorten(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private sealed record SourceVolume(
        long Id,
        string Serial,
        string Label,
        string Fs,
        long SizeBytes,
        long FirstSeenUtc,
        long LastSeenUtc,
        long LastScanId,
        long LastScanUtc,
        long FolderCount,
        long FileCount,
        long TotalBytes,
        int? DiskNo,
        string Description,
        string Comment,
        long ScanStartedUtc,
        long ScanFinishedUtc,
        long ScanFolderCount,
        long ScanFileCount,
        long ScanTotalBytes);

    private sealed class MainVolumeState
    {
        public long Id { get; init; }
        public long LastScanUtc { get; set; }
        public bool HasScan { get; set; }
        public int? DiskNo { get; set; }
        public string Description { get; set; } = "";
        public string Comment { get; set; } = "";
    }

    public long StartScan(long volumeId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO scans(volume_id, started_utc, status)
            VALUES($volume, $now, 'running')
            RETURNING id;
            """;
        command.Parameters.AddWithValue("$volume", volumeId);
        command.Parameters.AddWithValue("$now", NowMs());
        return Convert.ToInt64(command.ExecuteScalar());
    }

    public void FinishScan(long scanId, long volumeId, ScanResult result)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE scans SET
                    finished_utc = $now,
                    status = 'ok',
                    folder_count = $folders,
                    file_count = $files,
                    total_bytes = $bytes,
                    error = NULL
                WHERE id = $scan;
                """;
            command.Parameters.AddWithValue("$now", NowMs());
            command.Parameters.AddWithValue("$folders", result.FolderCount);
            command.Parameters.AddWithValue("$files", result.FileCount);
            command.Parameters.AddWithValue("$bytes", result.TotalBytes);
            command.Parameters.AddWithValue("$scan", scanId);
            command.ExecuteNonQuery();
        }

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE volumes SET
                    last_seen_utc = $now,
                    last_scan_id = $scan,
                    last_scan_utc = $now,
                    folder_count = $folders,
                    file_count = $files,
                    total_bytes = $bytes
                WHERE id = $volume;
                """;
            command.Parameters.AddWithValue("$now", NowMs());
            command.Parameters.AddWithValue("$scan", scanId);
            command.Parameters.AddWithValue("$folders", result.FolderCount);
            command.Parameters.AddWithValue("$files", result.FileCount);
            command.Parameters.AddWithValue("$bytes", result.TotalBytes);
            command.Parameters.AddWithValue("$volume", volumeId);
            command.ExecuteNonQuery();
        }

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM folders
                WHERE scan_id IN (SELECT id FROM scans WHERE volume_id = $volume AND id <> $scan);
                DELETE FROM scans WHERE volume_id = $volume AND id <> $scan;
                """;
            command.Parameters.AddWithValue("$volume", volumeId);
            command.Parameters.AddWithValue("$scan", scanId);
            command.ExecuteNonQuery();
        }

        transaction.Commit();
        TryCheckpoint(connection);
    }

    public void AbortScan(long scanId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM folders WHERE scan_id = $scan;
            DELETE FROM scans WHERE id = $scan;
            UPDATE volumes SET last_scan_id = NULL
            WHERE last_scan_id = $scan;
            """;
        command.Parameters.AddWithValue("$scan", scanId);
        command.ExecuteNonQuery();
        transaction.Commit();
        TryCheckpoint(connection);
    }

    private static void TryCheckpoint(SqliteConnection connection)
    {
        try
        {
            Execute(connection, "PRAGMA wal_checkpoint(TRUNCATE);");
        }
        catch
        {
            // контрольная точка не критична: WAL будет свёрнут позже
        }
    }

    public SearchResult Search(string query, SearchMode mode, int limit, CancellationToken cancellationToken = default)
    {
        var normalized = TextNorm.Normalize(query);
        if (normalized.Length == 0) return new SearchResult();

        string condition;
        string parameter;
        switch (mode)
        {
            case SearchMode.Exact:
                condition = "f.name_norm = $q";
                parameter = normalized;
                break;
            case SearchMode.StartsWith:
                condition = "f.name_norm LIKE $q ESCAPE '!'";
                parameter = EscapeLike(normalized) + "%";
                break;
            case SearchMode.Path:
                condition = "f.path_norm LIKE $q ESCAPE '!'";
                parameter = "%" + EscapeLike(normalized) + "%";
                break;
            default:
                condition = "f.name_norm LIKE $q ESCAPE '!'";
                parameter = "%" + EscapeLike(normalized) + "%";
                break;
        }

        var hits = new List<SearchHit>(limit);
        var truncated = false;

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT f.volume_id, v.label, v.serial, v.disk_no, v.description,
                   f.name, f.path, f.size_bytes, f.files_total, f.dirs_total, f.modified_utc
            FROM folders f
            JOIN volumes v ON v.id = f.volume_id AND v.last_scan_id = f.scan_id
            WHERE f.depth > 0 AND {condition}
            ORDER BY f.size_bytes DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$q", parameter);
        command.Parameters.AddWithValue("$limit", limit + 1);

        using var registration = cancellationToken.Register(() =>
        {
            try { command.Cancel(); } catch { }
        });

        try
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (hits.Count >= limit)
                {
                    truncated = true;
                    break;
                }

                hits.Add(new SearchHit
                {
                    VolumeId = reader.GetInt64(0),
                    VolumeLabel = reader.GetString(1),
                    Serial = reader.GetString(2),
                    DiskNo = reader.IsDBNull(3) ? null : reader.GetInt32(3),
                    Description = reader.IsDBNull(4) ? "" : reader.GetString(4),
                    Name = reader.GetString(5),
                    RelativePath = reader.GetString(6),
                    SizeBytes = reader.GetInt64(7),
                    FilesTotal = reader.GetInt64(8),
                    DirsTotal = reader.GetInt64(9),
                    ModifiedMs = reader.GetInt64(10)
                });
            }
        }
        catch (SqliteException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        return new SearchResult { Hits = hits, Truncated = truncated };
    }

    public (List<DuplicateGroup> Groups, bool Truncated) FindDuplicates(int limit, CancellationToken cancellationToken = default)
    {
        var groups = new List<DuplicateGroup>(limit);
        var truncated = false;

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT f.name_norm, MIN(f.name), COUNT(*) AS folder_count,
                   COUNT(DISTINCT f.volume_id) AS disk_count, SUM(f.size_bytes) AS total_size
            FROM folders f
            JOIN volumes v ON v.id = f.volume_id AND v.last_scan_id = f.scan_id
            WHERE f.depth > 0
            GROUP BY f.name_norm
            HAVING COUNT(DISTINCT f.volume_id) >= 2
            ORDER BY disk_count DESC, total_size DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit + 1);
        using var registration = cancellationToken.Register(() =>
        {
            try { command.Cancel(); } catch { }
        });

        try
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (groups.Count >= limit)
                {
                    truncated = true;
                    break;
                }

                groups.Add(new DuplicateGroup
                {
                    NameNorm = reader.GetString(0),
                    Name = reader.GetString(1),
                    FolderCount = reader.GetInt32(2),
                    DiskCount = reader.GetInt32(3),
                    TotalSizeBytes = reader.GetInt64(4)
                });
            }
        }
        catch (SqliteException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        return (groups, truncated);
    }

    public List<DuplicateDetail> GetDuplicateDetails(string nameNorm, int limit = 1000,
        CancellationToken cancellationToken = default)
    {
        var details = new List<DuplicateDetail>();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT v.label, v.serial, v.disk_no, v.description,
                   f.path, f.size_bytes, f.files_total, f.modified_utc
            FROM folders f
            JOIN volumes v ON v.id = f.volume_id AND v.last_scan_id = f.scan_id
            WHERE f.depth > 0 AND f.name_norm = $q
            ORDER BY CASE WHEN v.disk_no IS NULL THEN 1 ELSE 0 END, v.disk_no,
                     v.label COLLATE NOCASE, f.size_bytes DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$q", nameNorm);
        command.Parameters.AddWithValue("$limit", limit);
        using var registration = cancellationToken.Register(() =>
        {
            try { command.Cancel(); } catch { }
        });

        try
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                details.Add(new DuplicateDetail
                {
                    VolumeTitle = reader.GetString(0),
                    Serial = reader.GetString(1),
                    DiskNo = reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    Description = reader.IsDBNull(3) ? "" : reader.GetString(3),
                    DisplayPath = reader.GetString(4),
                    SizeBytes = reader.GetInt64(5),
                    FilesTotal = reader.GetInt64(6),
                    ModifiedMs = reader.GetInt64(7)
                });
            }
        }
        catch (SqliteException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        return details;
    }

    /// <summary>Все папки актуальных слепков, включая корни дисков, — для поиска одинаковых папок.</summary>
    public List<FolderNode> LoadFolders(CancellationToken cancellationToken = default)
    {
        var folders = new List<FolderNode>();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT f.id, f.volume_id, f.parent_id, f.name, f.name_norm, f.depth,
                   f.size_bytes, f.files_direct, f.files_total
            FROM folders f
            JOIN volumes v ON v.id = f.volume_id AND v.last_scan_id = f.scan_id;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            folders.Add(new FolderNode
            {
                Id = reader.GetInt64(0),
                VolumeId = reader.GetInt64(1),
                ParentId = reader.IsDBNull(2) ? null : reader.GetInt64(2),
                Name = reader.GetString(3),
                NameNorm = reader.GetString(4),
                Depth = reader.GetInt32(5),
                SizeBytes = reader.GetInt64(6),
                FilesDirect = reader.GetInt64(7),
                FilesTotal = reader.GetInt64(8)
            });
        }

        return folders;
    }

    public DbStats GetStats()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*), IFNULL(SUM(folder_count), 0),
                   IFNULL(SUM(file_count), 0), IFNULL(SUM(total_bytes), 0)
            FROM volumes WHERE last_scan_id IS NOT NULL;
            """;
        using var reader = command.ExecuteReader();
        reader.Read();
        return new DbStats(
            reader.GetInt32(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3));
    }

    public void RemoveVolume(long volumeId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM volumes WHERE id = $id;";
        command.Parameters.AddWithValue("$id", volumeId);
        command.ExecuteNonQuery();
    }

    public void DeleteAllData()
    {
        using var connection = Open();
        Execute(connection, "DELETE FROM folders; DELETE FROM scans; DELETE FROM volumes;");
        Execute(connection, "PRAGMA wal_checkpoint(TRUNCATE); VACUUM;");
    }

    public void Vacuum()
    {
        using var connection = Open();
        Execute(connection, "PRAGMA wal_checkpoint(TRUNCATE); VACUUM; PRAGMA optimize;");
    }

    private static string EscapeLike(string value) =>
        value.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_");

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
