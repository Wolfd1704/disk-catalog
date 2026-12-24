using System.Globalization;
using System.IO;
using System.Text;
using DiskCatalog.Models;

namespace DiskCatalog.Services;

/// <summary>Папка из слепка в виде узла дерева. Путь не хранится, а собирается по родителям.</summary>
public sealed class FolderNode
{
    public long Id { get; init; }
    public long VolumeId { get; init; }
    public long? ParentId { get; init; }
    public string Name { get; init; } = "";
    public string NameNorm { get; init; } = "";
    public int Depth { get; init; }
    public long SizeBytes { get; init; }
    public long FilesDirect { get; init; }
    public long FilesTotal { get; init; }

    public FolderNode? Parent { get; set; }
    public List<FolderNode> Children { get; } = new();

    /// <summary>Размер файлов, лежащих прямо в папке, без подпапок.</summary>
    public long DirectBytes { get; set; }

    public string Path => Parent is null ? "" :
        Parent.Parent is null ? Name : Parent.Path + "\\" + Name;
}

/// <summary>Результат анализа: группы одинаковых папок и список сбора по дискам.</summary>
public sealed class IdenticalAnalysis
{
    public List<IdenticalGroup> Groups { get; init; } = new();
    public List<CollectionRow> Plan { get; init; } = new();
    public long TotalBytes { get; init; }
    public long ExtraBytes { get; init; }
    public long UniqueBytes => TotalBytes - ExtraBytes;
}

/// <summary>
/// Ищет папки с одинаковым содержимым по слепкам: совпали размер до байта и число файлов.
/// Имена файлов в каталоге не хранятся, поэтому это очень вероятные копии, а не доказанные.
/// </summary>
public static class IdenticalFolderFinder
{
    /// <summary>
    /// Папки меньше этого размера не сравниваются: места в них почти нет, а список сбора они
    /// раздувают до десятков тысяч строк.
    /// </summary>
    public const long MinBytes = 100L * 1024 * 1024;

    /// <summary>
    /// Камеры и DVD выравнивают файлы по блокам, и размеры часто повторяются у разных кадров
    /// (у Sony ARW — всего пара сотен разных размеров). Если размер папки кратен блоку,
    /// совпадение засчитывается только при одинаковом имени папки.
    /// </summary>
    private const long BlockBytes = 512;

    /// <summary>Сравниваемая единица: папка целиком или только файлы, лежащие прямо в ней.</summary>
    private readonly record struct Unit(FolderNode Folder, bool DirectOnly)
    {
        public long SizeBytes => DirectOnly ? Folder.DirectBytes : Folder.SizeBytes;
        public long Files => DirectOnly ? Folder.FilesDirect : Folder.FilesTotal;
    }

    private readonly record struct Key(long SizeBytes, long Files, string Name);

    public static IdenticalAnalysis Analyze(IReadOnlyList<FolderNode> folders,
        IReadOnlyCollection<VolumeRow> volumes, CancellationToken cancellationToken = default)
    {
        LinkTree(folders);
        var volumeById = volumes.ToDictionary(v => v.Id);

        var candidates = new Dictionary<Key, List<Unit>>();
        foreach (var folder in folders)
        {
            // Корень диска целиком не сравнивается: в нём сравниваются папки и файлы по отдельности.
            if (folder.Parent is not null) AddCandidate(candidates, new Unit(folder, false));
            if (folder.Children.Count > 0 || folder.Parent is null) AddCandidate(candidates, new Unit(folder, true));
        }

        var skipped = new Dictionary<Unit, Unit>();
        var kept = new HashSet<Unit>();
        var wrappers = new HashSet<FolderNode>();
        var groups = new List<IdenticalGroup>();

        // От больших папок к маленьким: если совпала папка целиком, её подпапки отдельно не показываются.
        foreach (var (_, units) in candidates.Where(c => c.Value.Count > 1)
                     .OrderByDescending(c => c.Key.SizeBytes).ThenByDescending(c => c.Key.Files)
                     .ThenBy(c => c.Value.Min(u => u.Folder.Depth)))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var sameKey = units.ToHashSet();
            var copies = units
                .Where(u => !HasOuter(u, skipped.ContainsKey) && !HasOuter(u, sameKey.Contains)
                            && !wrappers.Contains(u.Folder))
                .OrderByDescending(u => HasOuter(u, kept.Contains))
                .ThenByDescending(SurroundingBytes)
                .ThenBy(u => volumeById[u.Folder.VolumeId].DiskNo ?? int.MaxValue)
                .ThenBy(u => u.Folder.VolumeId)
                .ThenBy(u => u.Folder.Path, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            if (copies.Count < 2) continue;

            var keeper = copies[0];
            kept.Add(keeper);
            foreach (var copy in copies.Skip(1))
            {
                skipped.Add(copy, keeper);
                // Папка-обёртка, в которой нет ничего, кроме этой копии, уже учтена вместе с ней.
                for (var outer = copy.Folder.Parent;
                     outer is not null && outer.SizeBytes == copy.SizeBytes && outer.FilesTotal == copy.Files;
                     outer = outer.Parent)
                {
                    wrappers.Add(outer);
                }
            }

            groups.Add(new IdenticalGroup
            {
                Name = GroupTitle(keeper),
                Path = "\\" + keeper.Folder.Path,
                SizeBytes = keeper.SizeBytes,
                FilesTotal = keeper.Files,
                DiskCount = copies.Select(u => u.Folder.VolumeId).Distinct().Count(),
                Copies = copies.Select((u, index) => new IdenticalCopy
                {
                    Volume = volumeById[u.Folder.VolumeId],
                    RelativePath = u.Folder.Path,
                    Folder = u.Folder,
                    DirectOnly = u.DirectOnly,
                    Take = index == 0
                }).ToList()
            });
        }

        return new IdenticalAnalysis
        {
            Groups = groups.OrderByDescending(g => g.ExtraBytes).ToList(),
            Plan = BuildPlan(folders, volumeById, skipped),
            TotalBytes = folders.Where(f => f.Parent is null).Sum(f => f.SizeBytes),
            ExtraBytes = groups.Sum(g => g.ExtraBytes)
        };
    }

    /// <summary>Сохраняет список сбора таблицей CSV, которую открывает Excel.</summary>
    public static void SavePlan(string filePath, IReadOnlyList<CollectionRow> plan)
    {
        var separator = CultureInfo.CurrentCulture.TextInfo.ListSeparator;
        using var writer = new StreamWriter(filePath, false, new UTF8Encoding(true));

        void Write(params string[] cells) => writer.WriteLine(string.Join(separator, cells.Select(Quote)));

        Write("№ диска", "Диск", "Серийный номер", "Что делать", "Папка", "Что именно",
            "Размер, ГБ", "Файлов", "Откуда взять вместо неё", "Дата слепка");
        foreach (var row in plan)
        {
            Write(
                row.Volume.DiskNo?.ToString(CultureInfo.InvariantCulture) ?? "",
                row.Volume.DiskTitle,
                row.Volume.Serial,
                row.Take ? "Взять" : "Пропустить",
                "\\" + row.RelativePath,
                row.Scope switch
                {
                    CollectionScope.DirectFiles => "только файлы без подпапок",
                    CollectionScope.Rest => "всё, кроме указанного отдельными строками",
                    _ => "папка целиком"
                },
                (row.SizeBytes / (1024.0 * 1024 * 1024)).ToString("0.###", CultureInfo.CurrentCulture),
                row.FilesTotal.ToString(CultureInfo.InvariantCulture),
                row.InsteadOf,
                Format.Day(row.Volume.LastScanMs));
        }
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

    private static void LinkTree(IReadOnlyList<FolderNode> folders)
    {
        var byId = folders.ToDictionary(f => f.Id);
        foreach (var folder in folders)
        {
            folder.DirectBytes += folder.SizeBytes;
            if (folder.ParentId is not { } parentId || !byId.TryGetValue(parentId, out var parent)) continue;
            folder.Parent = parent;
            parent.Children.Add(folder);
            parent.DirectBytes -= folder.SizeBytes;
        }
    }

    private static void AddCandidate(Dictionary<Key, List<Unit>> candidates, Unit unit)
    {
        if (unit.Files <= 0 || unit.SizeBytes < MinBytes) return;
        var name = unit.SizeBytes % BlockBytes == 0 ? unit.Folder.NameNorm : "";
        var key = new Key(unit.SizeBytes, unit.Files, name);
        if (!candidates.TryGetValue(key, out var list)) candidates[key] = list = new List<Unit>(1);
        list.Add(unit);
    }

    /// <summary>Есть ли папка, целиком включающая эту единицу и удовлетворяющая условию.</summary>
    private static bool HasOuter(Unit unit, Func<Unit, bool> matches)
    {
        for (var folder = unit.DirectOnly ? unit.Folder : unit.Folder.Parent; folder is not null; folder = folder.Parent)
        {
            if (matches(new Unit(folder, false))) return true;
        }
        return false;
    }

    /// <summary>
    /// Размер папки, в которой лежит копия: из более полной папки брать удобнее.
    /// Корень диска не считается — это не подборка, а весь диск.
    /// </summary>
    private static long SurroundingBytes(Unit unit)
    {
        var outer = unit.DirectOnly ? unit.Folder : unit.Folder.Parent;
        return outer?.Parent is null ? 0 : outer.SizeBytes;
    }

    /// <summary>Имя с папкой уровнем выше: «Record», «CLIP», «100CANON» сами по себе ничего не говорят.</summary>
    private static string GroupTitle(Unit unit)
    {
        var folder = unit.Folder;
        var title = folder.Parent is null ? "Корень диска" : folder.Name;
        if (unit.DirectOnly) title += " (файлы без подпапок)";
        return folder.Parent?.Parent is null ? title : $"{title} · {folder.Parent.Name}";
    }

    /// <summary>
    /// Делит каждый диск на «взять» и «пропустить» без пересечений: сумма строк равна объёму диска.
    /// </summary>
    private static List<CollectionRow> BuildPlan(IReadOnlyList<FolderNode> folders,
        Dictionary<long, VolumeRow> volumeById, Dictionary<Unit, Unit> skipped)
    {
        var partial = new HashSet<FolderNode>();
        foreach (var unit in skipped.Keys)
        {
            for (var folder = unit.DirectOnly ? unit.Folder : unit.Folder.Parent;
                 folder is not null && partial.Add(folder);
                 folder = folder.Parent)
            {
            }
        }

        var rows = new List<CollectionRow>();

        void AddRow(FolderNode folder, CollectionScope scope, long bytes, long files, Unit? keeper = null)
        {
            if (files <= 0) return;
            rows.Add(new CollectionRow
            {
                Volume = volumeById[folder.VolumeId],
                RelativePath = folder.Path,
                Scope = scope,
                SizeBytes = bytes,
                FilesTotal = files,
                Take = keeper is null,
                InsteadOf = keeper is { } k ? $"{volumeById[k.Folder.VolumeId].ReferenceText}: \\{k.Folder.Path}" : ""
            });
        }

        void Visit(FolderNode folder)
        {
            if (skipped.TryGetValue(new Unit(folder, false), out var keeper))
            {
                AddRow(folder, CollectionScope.Whole, folder.SizeBytes, folder.FilesTotal, keeper);
                return;
            }

            // Папки в корне диска перечисляются всегда, глубже — только если копией оказалась часть папки.
            var isRoot = folder.Parent is null;
            if (!isRoot && !partial.Contains(folder))
            {
                AddRow(folder, CollectionScope.Whole, folder.SizeBytes, folder.FilesTotal);
                return;
            }

            // Незатронутое берётся одной строкой, остальное расписано ниже.
            var directSkipped = skipped.TryGetValue(new Unit(folder, true), out var directKeeper);
            var listed = folder.Children
                .Where(c => isRoot || partial.Contains(c) || skipped.ContainsKey(new Unit(c, false)))
                .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            var bytes = folder.SizeBytes - listed.Sum(c => c.SizeBytes) - (directSkipped ? folder.DirectBytes : 0);
            var files = folder.FilesTotal - listed.Sum(c => c.FilesTotal) - (directSkipped ? folder.FilesDirect : 0);
            AddRow(folder, listed.Count == folder.Children.Count ? CollectionScope.DirectFiles : CollectionScope.Rest,
                bytes, files);
            if (directSkipped)
            {
                AddRow(folder, CollectionScope.DirectFiles, folder.DirectBytes, folder.FilesDirect, directKeeper);
            }

            foreach (var child in listed) Visit(child);
        }

        foreach (var root in folders.Where(f => f.Parent is null)
                     .OrderBy(f => volumeById[f.VolumeId].DiskNo ?? int.MaxValue).ThenBy(f => f.VolumeId))
        {
            Visit(root);
        }

        return rows;
    }
}
