using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using DiskCatalog.Models;

namespace DiskCatalog.Services;

/// <summary>Съёмка на диске: одна строка вкладки «Сбор архива» и одна папка в архиве.</summary>
public sealed class CollectUnit : INotifyPropertyChanged
{
    private bool _selected;
    private bool _takeCopy;
    private string _yearText = "";
    private string _name = "";

    public VolumeRow Volume { get; init; } = new();
    public FolderNode Folder { get; init; } = new();

    /// <summary>Только файлы, лежащие прямо в папке: подпапки показаны отдельными строками.</summary>
    public bool DirectOnly { get; init; }

    public string SourcePath => Folder.Path;

    /// <summary>Ключ в журнале. Звёздочка недопустима в именах, поэтому с папкой не спутать.</summary>
    public string Key => DirectOnly ? SourcePath + "\\*" : SourcePath;

    public string SourceText => "\\" + SourcePath + (DirectOnly ? " (файлы без подпапок)" : "");

    /// <summary>Съёмка нужна в архиве. Остаётся и у собранной: на неё опираются копии с других дисков.</summary>
    public bool Selected
    {
        get => _selected;
        set
        {
            if (Set(ref _selected, value)) Raise(nameof(Checked));
        }
    }

    /// <summary>Скопировать, хотя такая же папка берётся с другого места.</summary>
    public bool TakeCopy
    {
        get => _takeCopy;
        set
        {
            if (Set(ref _takeCopy, value)) Raise(nameof(Checked));
        }
    }

    /// <summary>Галочка в списке: копировать при ближайшем запуске.</summary>
    public bool Checked
    {
        get => !IsDone && (IsCopy ? TakeCopy : Selected);
        set
        {
            if (IsCopy) TakeCopy = value;
            else Selected = value;
        }
    }

    /// <summary>Год папки в архиве. Пустой — съёмка попадёт в «_Разобрать».</summary>
    public string YearText
    {
        get => _yearText;
        set
        {
            if (Set(ref _yearText, value.Trim())) Raise(nameof(YearIsValid));
        }
    }

    public string Name
    {
        get => _name;
        set => Set(ref _name, value);
    }

    public bool YearIsValid => YearText.Length == 0 || CollectionPlanner.ParseYear(YearText) is not null;

    public long TotalBytes => DirectOnly ? Folder.DirectBytes : Folder.SizeBytes;
    public long TotalFiles => DirectOnly ? Folder.FilesDirect : Folder.FilesTotal;

    // Заполняет CollectionPlanner.Recalculate.
    public long LeftBytes { get; internal set; }
    public long LeftFiles { get; internal set; }
    public long DoneBytes { get; internal set; }
    public long SkippedBytes { get; internal set; }
    public string CopyOf { get; internal set; } = "";

    /// <summary>Место в архиве уже выбрано: копирование начиналось.</summary>
    public bool Started { get; internal set; }

    internal HashSet<FolderNode> SkippedFolders { get; } = new();
    internal HashSet<FolderNode> SkippedDirect { get; } = new();

    public bool IsDone => LeftFiles == 0 && DoneBytes > 0;
    public bool IsCopy => LeftFiles == 0 && DoneBytes == 0 && SkippedBytes > 0;

    /// <summary>Сколько скопируется при запуске. Отмеченная копия берётся целиком.</summary>
    public long PlannedBytes => !Checked ? 0 : IsCopy ? SkippedBytes : LeftBytes;

    public bool CanSelect => !IsDone;
    public bool CanRename => !IsDone && !Started;
    public string SizeText => Format.Bytes(TotalBytes);
    public string FilesText => Format.Number(TotalFiles);

    public string StateText
    {
        get
        {
            if (IsDone) return SkippedBytes > 0 ? $"Собрано, кроме копий на {Format.Bytes(SkippedBytes)}" : "Собрано";
            if (IsCopy) return "Копия: " + CopyOf;
            if (DoneBytes > 0) return "Осталось " + Format.Bytes(LeftBytes);
            return SkippedBytes > 0 ? $"Без копий на {Format.Bytes(SkippedBytes)}" : "";
        }
    }

    public string StateTooltip => SkippedBytes == 0 ? StateText :
        $"{StateText}\nТакая же по размеру и числу файлов папка берётся с другого места:\n{CopyOf}";

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void RaiseState()
    {
        foreach (var name in new[] { nameof(Checked), nameof(StateText), nameof(StateTooltip), nameof(IsDone), nameof(IsCopy),
                     nameof(CanSelect), nameof(CanRename) })
        {
            Raise(name);
        }
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

public sealed class CollectDisk : INotifyPropertyChanged
{
    public VolumeRow Volume { get; init; } = new();
    public List<CollectUnit> Units { get; } = new();

    public int? DiskNo => Volume.DiskNo;
    public string DiskNoText => Volume.DiskNoText;
    public string DiskTitle => Volume.DiskTitle;
    public string Mount { get; set; } = "";
    public string MountText => Mount.Length == 0 ? "—" : Mount;

    /// <summary>Отмечено, но ещё не собрано.</summary>
    public long LeftBytes { get; private set; }
    public string LeftText => LeftBytes > 0 ? Format.Bytes(LeftBytes) : Units.Any(u => u.DoneBytes > 0) ? "собран" : "—";

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Recalculate()
    {
        LeftBytes = Units.Sum(u => u.PlannedBytes);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }
}

/// <summary>
/// Делит слепки на съёмки, подставляет год по названию папки и решает, какие крупные копии
/// не копировать, потому что такая же папка уже собрана или отмечена на другом диске.
/// </summary>
public sealed class CollectionPlanner
{
    /// <summary>
    /// Копии мельче копируются: совпадение размера и числа файлов — не доказательство, а место
    /// в основном занимают крупные. Мелкие потом точно, по содержимому, найдёт поиск дубликатов.
    /// </summary>
    public const long MinSkipBytes = 10L * 1024 * 1024 * 1024;

    public const string NoName = "Без названия";

    private const int YearSearchDepth = 3;

    private static readonly Regex YearRegex = new(
        @"(?<!\d)(?<y>19[89]\d|20\d\d)(?!\d)|(?<!\d)(?<y>19[89]\d|20\d\d)(?:0[1-9]|1[0-2])(?:[0-3]\d)?(?!\d)",
        RegexOptions.Compiled);

    /// <summary>Слова, которые рядом с годом ничего не уточняют: «Фото 2015» — это папка года, а не съёмка.</summary>
    private static readonly Regex PlainWords = new(
        @"\b(фото|фотографии|фотки|foto|photo|photos|видео|video|съемки|съемка|архив|год|года|г)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Не съёмки. Такие папки не разбираются по годам, даже если внутри «2011 - Альбом».</summary>
    private static readonly Regex OtherContent = new(
        @"^\W*(фильм|кино|сериал|мульт|музык|аудио|книг|журнал|дистрибутив|программ|игр|movie|film|music|audio|book|soft|distrib|game)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly List<IdenticalGroup> _groups;
    private readonly List<(string Serial, string Key)> _splits = new();

    /// <summary>Строки, которым принадлежит папка. Ключ DirectOnly — файлы без подпапок.</summary>
    private readonly Dictionary<(FolderNode Folder, bool DirectOnly), CollectUnit> _units = new();

    public CollectionPlanner(IReadOnlyList<FolderNode> folders, IReadOnlyCollection<VolumeRow> volumes,
        long minSkipBytes = MinSkipBytes, CancellationToken cancellationToken = default)
    {
        _groups = IdenticalFolderFinder.Analyze(folders, volumes, cancellationToken).Groups
            .Where(g => g.SizeBytes >= minSkipBytes).ToList();

        var volumeById = volumes.ToDictionary(v => v.Id);
        foreach (var root in folders.Where(f => f.Parent is null)
                     .OrderBy(f => volumeById[f.VolumeId].DiskNo ?? int.MaxValue).ThenBy(f => f.VolumeId))
        {
            var disk = new CollectDisk { Volume = volumeById[root.VolumeId] };
            AddContents(disk.Units, disk.Volume, root, null);
            Disks.Add(disk);
        }
    }

    public List<CollectDisk> Disks { get; } = new();

    public static int? ParseYear(string text) =>
        text.Length == 4 && int.TryParse(text, out var year) && year >= 1980 && year <= DateTime.Now.Year + 1
            ? year
            : null;

    /// <summary>Заменяет строку строками её подпапок. Год остаётся, если он уже известен.</summary>
    public bool Split(CollectDisk disk, CollectUnit unit)
    {
        if (unit.DirectOnly || unit.Started || unit.IsDone || unit.Folder.Children.All(c => c.FilesTotal == 0)) return false;

        _units.Remove((unit.Folder, false));
        var parts = new List<CollectUnit>();
        // Часть съёмки не должна терять её название: «Видео - 2016 Исландия».
        var year = ParseYear(unit.YearText);
        AddContents(parts, disk.Volume, unit.Folder, year, year is null || IsPlain(unit.Folder.Name) ? "" : unit.Name);
        foreach (var part in parts) part.Selected = unit.Selected;

        var index = disk.Units.IndexOf(unit);
        disk.Units.RemoveAt(index);
        disk.Units.InsertRange(index, parts);
        _splits.Add((disk.Volume.Serial, unit.Key));
        return true;
    }

    /// <summary>После перезапуска программы: снова разбивает и отмечает то, что уже начали копировать.</summary>
    public void RestoreFrom(CollectionJournal journal)
    {
        foreach (var disk in Disks)
        {
            var serial = disk.Volume.Serial;
            while (disk.Units.FirstOrDefault(u => !u.DirectOnly && journal.TargetOf(serial, u.Key) is null &&
                                                  journal.HasPartsOf(serial, u.SourcePath)) is { } unit &&
                   Split(disk, unit))
            {
            }

            foreach (var unit in disk.Units.Where(u => journal.TargetOf(serial, u.Key) is not null)) unit.Selected = true;
        }
    }

    /// <summary>Переносит галочки, годы и названия из прежнего списка, если каталог перечитан заново.</summary>
    public void CopyChoicesFrom(CollectionPlanner previous)
    {
        foreach (var (serial, key) in previous._splits)
        {
            var disk = Disks.FirstOrDefault(d => d.Volume.Serial == serial);
            if (disk?.Units.FirstOrDefault(u => u.Key == key) is { } unit) Split(disk, unit);
        }

        var choices = previous.Disks.SelectMany(d => d.Units).ToDictionary(u => (u.Volume.Serial, u.Key));
        foreach (var unit in Disks.SelectMany(d => d.Units))
        {
            if (!choices.TryGetValue((unit.Volume.Serial, unit.Key), out var choice)) continue;
            unit.Selected = choice.Selected;
            unit.TakeCopy = choice.TakeCopy;
            unit.YearText = choice.YearText;
            unit.Name = choice.Name;
        }
    }

    /// <summary>Пересчитывает копии и остаток: после копирования или изменения галочек.</summary>
    public void Recalculate(CollectionJournal journal)
    {
        var skipped = new Dictionary<(FolderNode, bool), string>();
        foreach (var group in _groups)
        {
            // Копия пропускается, только если такая же папка уже в архиве или отмечена для сбора.
            var keeper = group.Copies.FirstOrDefault(c => IsCollected(c, journal)) ??
                         group.Copies.FirstOrDefault(c => IsPlanned(c.Folder!, c.DirectOnly));
            if (keeper is null) continue;
            foreach (var copy in group.Copies.Where(c => c != keeper))
            {
                skipped[(copy.Folder!, copy.DirectOnly)] = $"{keeper.Volume.ReferenceText}: \\{keeper.RelativePath}";
            }
        }

        foreach (var disk in Disks)
        {
            foreach (var unit in disk.Units) Recalculate(unit, journal, skipped);
            disk.Recalculate();
        }
    }

    private static void Recalculate(CollectUnit unit, CollectionJournal journal,
        Dictionary<(FolderNode, bool), string> skipped)
    {
        long leftBytes = 0, leftFiles = 0, doneBytes = 0, skippedBytes = 0;
        var serial = unit.Volume.Serial;
        unit.CopyOf = "";
        unit.SkippedFolders.Clear();
        unit.SkippedDirect.Clear();

        void Visit(FolderNode folder, string? copyOf)
        {
            if (copyOf is null && !unit.DirectOnly && skipped.TryGetValue((folder, false), out copyOf))
            {
                unit.SkippedFolders.Add(folder);
            }

            if (folder.FilesDirect > 0)
            {
                var directCopyOf = copyOf;
                if (journal.IsCollected(serial, folder.Path, folder.FilesDirect, folder.DirectBytes))
                {
                    doneBytes += folder.DirectBytes;
                }
                else if (directCopyOf is not null || skipped.TryGetValue((folder, true), out directCopyOf))
                {
                    if (copyOf is null) unit.SkippedDirect.Add(folder);
                    skippedBytes += folder.DirectBytes;
                    if (unit.CopyOf.Length == 0) unit.CopyOf = directCopyOf;
                }
                else
                {
                    leftFiles += folder.FilesDirect;
                    leftBytes += folder.DirectBytes;
                }
            }

            if (unit.DirectOnly) return;
            foreach (var child in folder.Children) Visit(child, copyOf);
        }

        // Строка могла оказаться внутри папки, которая целиком — копия.
        string? outerCopyOf = null;
        for (var outer = unit.DirectOnly ? unit.Folder : unit.Folder.Parent;
             outer is not null && outerCopyOf is null;
             outer = outer.Parent)
        {
            skipped.TryGetValue((outer, false), out outerCopyOf);
        }
        if (outerCopyOf is not null) (unit.DirectOnly ? unit.SkippedDirect : unit.SkippedFolders).Add(unit.Folder);

        Visit(unit.Folder, outerCopyOf);
        unit.LeftBytes = leftBytes;
        unit.LeftFiles = leftFiles;
        unit.DoneBytes = doneBytes;
        unit.SkippedBytes = skippedBytes;

        if (journal.TargetOf(serial, unit.Key) is { } target)
        {
            unit.Started = true;
            var parts = target.Split('\\', 2);
            unit.YearText = ParseYear(parts[0]) is null ? "" : parts[0];
            unit.Name = parts[^1];
        }
        unit.RaiseState();
    }

    private static bool IsCollected(IdenticalCopy copy, CollectionJournal journal)
    {
        var serial = copy.Volume.Serial;
        bool Check(FolderNode folder) =>
            (folder.FilesDirect == 0 ||
             journal.IsCollected(serial, folder.Path, folder.FilesDirect, folder.DirectBytes)) &&
            (copy.DirectOnly || folder.Children.All(Check));
        return Check(copy.Folder!);
    }

    /// <summary>Отмечено ли всё содержимое папки. Папка может лежать внутри строки или сама состоять из строк.</summary>
    private bool IsPlanned(FolderNode folder, bool directOnly)
    {
        for (var outer = folder; outer is not null; outer = outer.Parent)
        {
            if (_units.TryGetValue((outer, false), out var unit)) return unit.Selected;
        }

        if (folder.FilesDirect > 0 && !(_units.TryGetValue((folder, true), out var direct) && direct.Selected)) return false;
        return directOnly || folder.Children.Where(c => c.FilesTotal > 0).All(IsPlannedBelow);
    }

    private bool IsPlannedBelow(FolderNode folder) =>
        _units.TryGetValue((folder, false), out var unit)
            ? unit.Selected
            : (folder.FilesDirect == 0 || _units.TryGetValue((folder, true), out var direct) && direct.Selected) &&
              folder.Children.Where(c => c.FilesTotal > 0).All(IsPlannedBelow);

    // ------------------------------------------------------------ съёмки и годы

    /// <param name="origin">Чем папка с годами отличается от других: «07 Июль» без «iPhone 13» непонятен.</param>
    private void AddContents(List<CollectUnit> units, VolumeRow volume, FolderNode folder, int? year, string origin = "")
    {
        if (folder.FilesDirect > 0) AddUnit(units, volume, folder, true, year, origin);

        foreach (var child in folder.Children.Where(c => c.FilesTotal > 0)
                     .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (year is not null)
            {
                AddUnit(units, volume, child, false, year, origin);
                continue;
            }

            var years = YearsIn(child.Name);
            var holdsYears = !OtherContent.IsMatch(child.Name) && HoldsYears(child);
            if (years.Count == 1 && IsPlainYear(child.Name)) AddContents(units, volume, child, years[0], origin);
            else if (years.Count == 1 || years.Count > 1 && !holdsYears) AddUnit(units, volume, child, false, years[0], origin);
            else if (holdsYears) AddContents(units, volume, child, null, IsPlain(child.Name) ? origin : child.Name);
            else AddUnit(units, volume, child, false, null, "");
        }
    }

    private void AddUnit(List<CollectUnit> units, VolumeRow volume, FolderNode folder, bool directOnly, int? year,
        string origin)
    {
        var name = directOnly ? NoName : folder.Name;
        var unit = new CollectUnit
        {
            Volume = volume,
            Folder = folder,
            DirectOnly = directOnly,
            YearText = year?.ToString() ?? "",
            Name = CollectionCopier.SafeName(origin.Length == 0 ? name : $"{name} - {origin}"),
            Selected = year is not null
        };
        units.Add(unit);
        _units[(folder, directOnly)] = unit;
    }

    private static List<int> YearsIn(string name) =>
        YearRegex.Matches(name).Select(m => ParseYear(m.Groups["y"].Value)).OfType<int>().Distinct().ToList();

    private static bool IsPlainYear(string name) => IsPlain(YearRegex.Replace(name, " "));

    private static bool IsPlain(string text) =>
        !PlainWords.Replace(text.Replace('ё', 'е'), " ").Any(char.IsLetterOrDigit);

    /// <summary>
    /// Папка вроде «Фото», внутри которой всё разложено по годам. Год должен стоять в начале названия
    /// и занимать больше половины объёма, иначе по годам рассыпались бы фильмы и документы.
    /// </summary>
    private static bool HoldsYears(FolderNode folder)
    {
        long YearBytes(FolderNode parent, int depth) => parent.Children.Sum(child =>
            LeadsWithYear(child.Name) ? child.SizeBytes : depth < YearSearchDepth ? YearBytes(child, depth + 1) : 0);

        return YearBytes(folder, 1) * 2 > folder.SizeBytes;
    }

    private static bool LeadsWithYear(string name)
    {
        var match = YearRegex.Match(name);
        return match.Success && ParseYear(match.Groups["y"].Value) is not null && IsPlain(name[..match.Index]);
    }
}
