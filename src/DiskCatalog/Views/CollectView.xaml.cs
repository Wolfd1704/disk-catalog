using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DiskCatalog.Models;
using DiskCatalog.Services;
using Microsoft.Win32;

namespace DiskCatalog.Views;

/// <summary>Вкладка «Сбор архива»: что ещё не собрано с каждого диска и копирование с проверкой.</summary>
public partial class CollectView : UserControl
{
    private const int ErrorsInMessage = 5;
    private const int GroupsInMessage = 8;

    private CatalogDatabase _db = null!;
    private Func<bool> _isBusy = () => false;
    private Action<string> _setStatus = _ => { };
    private Func<Task> _refreshDrives = () => Task.CompletedTask;

    private List<DriveRow> _drives = new();
    private CollectionPlanner? _planner;
    private CollectionJournal _journal = CollectionJournal.Empty;
    private string _archive = "";
    private bool _outdated = true;
    private bool _loading;
    private bool _recalculationQueued;
    private bool _closing;
    private CancellationTokenSource? _cts;
    private Task _run = Task.CompletedTask;

    public CollectView() => InitializeComponent();

    /// <summary>Идёт копирование или проверка диска.</summary>
    public bool IsRunning { get; private set; }
    public bool IsChecking { get; private set; }

    private Window Owner => Window.GetWindow(this)!;
    private CollectDisk? CurrentDisk => DisksGrid.SelectedItem as CollectDisk;

    /// <summary>Путь к архиву хранится рядом с базой: у другой базы может быть другой архив.</summary>
    private string ArchiveSettingPath => Path.ChangeExtension(_db.Path, ".archive.txt");

    public void Initialize(CatalogDatabase database, Func<bool> isBusy, Action<string> setStatus, Func<Task> refreshDrives)
    {
        _db = database;
        _isBusy = isBusy;
        _setStatus = setStatus;
        _refreshDrives = refreshDrives;
        try
        {
            if (File.Exists(ArchiveSettingPath)) _archive = File.ReadAllText(ArchiveSettingPath).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // не прочиталось — папку архива выберут заново
        }

        IsVisibleChanged += async (_, _) => await ReloadIfNeededAsync();
    }

    /// <summary>Каталог изменился: список нужно построить заново.</summary>
    public async Task InvalidateAsync()
    {
        _outdated = true;
        await ReloadIfNeededAsync();
    }

    public async Task UpdateDrivesAsync(IEnumerable<DriveRow> drives)
    {
        var archiveSerial = ArchiveSerial;
        _drives = drives.ToList();
        if (ArchiveSerial != archiveSerial) _outdated = true;
        if (IsRunning) return;

        ShowMounts();
        if (_planner is not null && !_outdated) LoadJournal();
        ShowState();
        await ReloadIfNeededAsync();
    }

    /// <summary>Перед закрытием программы: останавливает копирование или проверку и ждёт, пока недокопированный файл будет убран.</summary>
    public async Task StopAsync()
    {
        _closing = true;
        _cts?.Cancel();
        await _run;
    }

    // ------------------------------------------------------------------ список

    private bool ArchiveIsReady => _archive.Length > 0 && Directory.Exists(_archive);

    /// <summary>Серийный номер диска с архивом. Этот диск в сборе не участвует: он место назначения.</summary>
    private string ArchiveSerial => _archive.Length == 0
        ? ""
        : _drives.FirstOrDefault(d => d.RootPath.Equals(Path.GetPathRoot(_archive), StringComparison.OrdinalIgnoreCase))?.Serial ?? "";

    private async Task ReloadIfNeededAsync()
    {
        if (!IsVisible || !_outdated || _loading || IsRunning) return;
        _loading = true;
        var selected = CurrentDisk?.Volume.Serial;
        if (_planner is null) EmptyText.Text = "Читаю каталог…";
        try
        {
            var previous = _planner;
            while (_outdated)
            {
                _outdated = false;
                var archiveSerial = ArchiveSerial;
                _planner = await Task.Run(() =>
                {
                    var volumes = _db.ListVolumes().Where(v => v.Serial != archiveSerial).ToList();
                    var ids = volumes.Select(v => v.Id).ToHashSet();
                    return new CollectionPlanner(_db.LoadFolders().Where(f => ids.Contains(f.VolumeId)).ToList(), volumes);
                });
            }

            LoadJournal();
            _planner!.RestoreFrom(_journal);
            if (previous is not null) _planner.CopyChoicesFrom(previous);
            _planner.Recalculate(_journal);

            foreach (var unit in _planner.Disks.SelectMany(d => d.Units)) unit.PropertyChanged += Unit_PropertyChanged;
            ShowMounts();
            DisksGrid.ItemsSource = _planner.Disks;
            DisksGrid.SelectedItem = _planner.Disks.FirstOrDefault(d => d.Volume.Serial == selected) ??
                                     _planner.Disks.FirstOrDefault(d => d.Mount.Length > 0 && d.LeftBytes > 0) ??
                                     _planner.Disks.FirstOrDefault();
        }
        catch (Exception ex)
        {
            _planner = null;
            DisksGrid.ItemsSource = null;
            Dialogs.Error(Owner, "Не удалось прочитать каталог", ex.Message);
        }
        finally
        {
            _loading = false;
            ShowState();
        }
    }

    private void ShowMounts()
    {
        if (_planner is null) return;
        foreach (var disk in _planner.Disks)
        {
            disk.Mount = _drives.FirstOrDefault(d => d.Serial == disk.Volume.Serial)?.Mount ?? "";
        }
    }

    private void LoadJournal()
    {
        try
        {
            _journal = ArchiveIsReady ? CollectionJournal.Load(_archive) : CollectionJournal.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Без журнала программа не знает, что уже собрано, поэтому копировать нельзя.
            _journal = CollectionJournal.Empty;
            _archive = "";
            Dialogs.Error(Owner, "Не удалось прочитать журнал сбора", ex.Message + "\n\nВыберите папку архива ещё раз.");
        }
        _planner?.Recalculate(_journal);
    }

    private void Unit_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CollectUnit.YearText)) ShowState();
        if (e.PropertyName is not (nameof(CollectUnit.Selected) or nameof(CollectUnit.TakeCopy)) || _recalculationQueued) return;
        _recalculationQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _recalculationQueued = false;
            if (IsRunning) return;
            _planner?.Recalculate(_journal);
            ShowState();
        });
    }

    private void ShowState()
    {
        var free = ArchiveIsReady ? CollectionCopier.FreeSpace(_archive) : null;
        ArchiveText.Text = _archive.Length == 0 ? "не выбрана" : ArchiveIsReady ? _archive : _archive + " — диск не подключён";
        ArchiveFreeText.Text = free is null ? "" : "свободно " + Format.Bytes(free.Value);

        var left = _planner?.Disks.Sum(d => d.LeftBytes) ?? 0;
        DisksHeader.Text = left > 0 ? $"Осталось собрать {Format.Bytes(left)}" : "Диски";
        if (_planner is not null)
        {
            EmptyText.Text = _planner.Disks.Count == 0
                ? "В каталоге пока нет дисков. Сначала просканируйте их на вкладке «Сканирование»."
                : CurrentDisk is { Units.Count: 0 } ? "На этом диске нет файлов." : "";
        }

        var disk = CurrentDisk;
        var chosen = disk?.Units.Where(u => u.Checked).ToList() ?? new List<CollectUnit>();
        var ignored = disk?.Units.Where(u => !u.Selected && u.YearText.Length == 0 && u is { IsDone: false, IsCopy: false }).ToList()
                      ?? new List<CollectUnit>();
        UnitsHeader.Text = disk is null
            ? "Папки"
            : disk.Volume.ReferenceText + " · " +
              (chosen.Count > 0 ? $"отмечено: {CountText(chosen.Count)}, {Format.Bytes(chosen.Sum(u => u.PlannedBytes))}" :
                  disk.Units.Any(u => u.DoneBytes > 0) ? "всё отмеченное собрано" : "ничего не отмечено") +
              (ignored.Count == 0 ? "" : $" · без года, не отмечено: {CountText(ignored.Count)}, {Format.Bytes(ignored.Sum(u => u.TotalBytes))}");

        StartButton.IsEnabled = chosen.Count > 0 && !IsRunning;
        CheckButton.IsEnabled = disk is not null;
        SplitButton.IsEnabled = !IsRunning && UnitsGrid.SelectedItem is CollectUnit { DirectOnly: false, CanRename: true };
        ChooseArchiveButton.IsEnabled = !IsRunning;
        DisksGrid.IsEnabled = !IsRunning;
        UnitsGrid.IsEnabled = !IsRunning;
        StartButton.Visibility = CheckButton.Visibility = IsRunning ? Visibility.Collapsed : Visibility.Visible;
        StopButton.Visibility = ProgressCard.Visibility = IsRunning ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string CountText(int count) => $"{Format.Number(count)} {MainWindow.Plural(count, "папка", "папки", "папок")}";

    private static string FilesText(long count) =>
        $"{Format.Number(count)} {MainWindow.Plural((int)count, "файл", "файла", "файлов")}";

    private void DisksGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UnitsGrid.ItemsSource = CurrentDisk?.Units.ToList();
        ShowState();
    }

    private void UnitsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowState();

    private void Split_Click(object sender, RoutedEventArgs e)
    {
        if (_planner is null || CurrentDisk is not { } disk || UnitsGrid.SelectedItem is not CollectUnit unit) return;

        var before = disk.Units.ToHashSet();
        if (!_planner.Split(disk, unit))
        {
            Dialogs.Info(Owner, "Нечего разбивать", "В этой папке нет подпапок с файлами.");
            return;
        }

        var added = disk.Units.Where(u => !before.Contains(u)).ToList();
        foreach (var part in added) part.PropertyChanged += Unit_PropertyChanged;
        _planner.Recalculate(_journal);
        UnitsGrid.ItemsSource = disk.Units.ToList();
        UnitsGrid.SelectedItem = added.FirstOrDefault();
        if (UnitsGrid.SelectedItem is not null) UnitsGrid.ScrollIntoView(UnitsGrid.SelectedItem);
        ShowState();
    }

    private async void ChooseArchive_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Папка архива: внутри неё появятся папки по годам",
            InitialDirectory = ArchiveIsReady ? _archive : ""
        };
        if (dialog.ShowDialog(Owner) != true) return;

        _archive = dialog.FolderName;
        _outdated = true;
        try
        {
            File.WriteAllText(ArchiveSettingPath, _archive);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Dialogs.Error(Owner, "Папка архива не запомнится", ex.Message);
        }

        var archiveDisk = _planner?.Disks.FirstOrDefault(d => d.Volume.Serial == ArchiveSerial);
        if (archiveDisk is not null)
        {
            Dialogs.Info(Owner, "Диск с архивом в сборе не участвует",
                $"Архив будет на диске {archiveDisk.Volume.ReferenceText}, поэтому из списка он исчезнет. " +
                "Если на нём лежат старые съёмки, перенесите их в папки по годам сами.");
        }
        await ReloadIfNeededAsync();
    }

    // -------------------------------------------------------------- копирование

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (IsRunning || _planner is null || CurrentDisk is not { } disk) return;
        if (await FindDriveAsync(disk) is not { } drive) return;

        var chosen = disk.Units.Where(u => u.Checked).ToList();
        if (chosen.FirstOrDefault(u => !u.YearIsValid) is { } wrong)
        {
            UnitsGrid.SelectedItem = wrong;
            UnitsGrid.ScrollIntoView(wrong);
            Dialogs.Info(Owner, "Проверьте год", $"У папки {wrong.SourceText} год указан как «{wrong.YearText}». " +
                "Нужны четыре цифры, например 2015, или пустое поле.");
            return;
        }

        var bytes = chosen.Sum(u => u.PlannedBytes);
        if (CollectionCopier.FreeSpace(_archive) is { } free && free < bytes)
        {
            Dialogs.Info(Owner, "Не хватает места",
                $"Отмечено {Format.Bytes(bytes)}, а в архиве свободно {Format.Bytes(free)}. Снимите галочки с части папок.");
            return;
        }

        var withoutYear = chosen.Count(u => u.YearText.Length == 0);
        if (!Dialogs.Confirm(Owner, "Начать копирование?",
                $"Диск: {drive.Mount} {disk.Volume.ReferenceText}\nВ архив: {_archive}\n" +
                $"Отмечено: {CountText(chosen.Count)}, {Format.Bytes(bytes)}\n" +
                (withoutYear > 0 ? $"Без года, попадут в «{CollectionCopier.UnsortedFolder}»: {CountText(withoutYear)}\n" : "") +
                "\nКопирование можно остановить и потом продолжить: собранное второй раз не копируется.",
                "Начать"))
        {
            return;
        }

        // Неотмеченные копии тоже передаются: если они изменились после сканирования, их нужно взять.
        var units = disk.Units.Where(u => u.Checked || u is { IsCopy: true, Selected: true }).ToList();
        _run = CollectAsync(disk, drive, units);
        await _run;
    }

    private async Task CollectAsync(CollectDisk disk, DriveRow drive, List<CollectUnit> units)
    {
        var progress = new Progress<CollectProgress>(value => ShowProgress("\\" + value.CurrentPath, value.BytesDone, value.BytesTotal,
            $"файлов: {Format.Number(value.FilesDone)} · ошибок: {Format.Number(value.ErrorCount)}", value.Elapsed, " вместе с проверкой"));
        var result = await RunAsync($"Сбор архива: {disk.Volume.ReferenceText}", "Копирование прервано",
            token => CollectionCopier.Run(drive.RootPath, _archive, units, _journal, progress, token));

        if (result is not null && !(_closing && result.Errors.Count == 0)) ShowResult(result);
        await _refreshDrives();
    }

    /// <summary>Подключённый диск, с которым можно работать; иначе объясняет, чего не хватает, и возвращает null.</summary>
    private async Task<DriveRow?> FindDriveAsync(CollectDisk disk)
    {
        if (_isBusy())
        {
            Dialogs.Info(Owner, "Программа занята", "Дождитесь окончания сканирования или операции с базой.");
            return null;
        }
        if (!ArchiveIsReady)
        {
            Dialogs.Info(Owner, "Выберите папку архива",
                _archive.Length == 0
                    ? "Нажмите «Выбрать папку…» и укажите папку на диске-хранилище, например X:\\Архив."
                    : $"Папка {_archive} сейчас недоступна. Подключите диск с архивом или выберите папку заново.");
            return null;
        }

        var drive = (await Task.Run(DriveService.GetDrives)).FirstOrDefault(d => d.Serial == disk.Volume.Serial);
        if (drive is null)
        {
            Dialogs.Info(Owner, "Диск не подключён",
                $"Подключите диск {disk.Volume.ReferenceText}. Программа узнает его по серийному номеру.");
        }
        return drive;
    }

    /// <summary>Выполняет долгую работу в фоне: ход показан внизу, «Остановить» прерывает.</summary>
    private async Task<T?> RunAsync<T>(string status, string failure, Func<CancellationToken, T> work) where T : class
    {
        IsRunning = true;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        StopButton.IsEnabled = true;
        Progress.Value = 0;
        ProgressTitle.Text = "Подготовка…";
        ProgressDetails.Text = "";
        ShowState();
        _setStatus(status);

        try
        {
            return await Task.Run(() => work(token));
        }
        catch (Exception ex)
        {
            _setStatus(failure);
            Dialogs.Error(Owner, failure, ex.Message);
            return null;
        }
        finally
        {
            IsRunning = IsChecking = false;
            _cts.Dispose();
            _cts = null;
            LoadJournal();
            ShowState();
        }
    }

    private void ShowProgress(string title, long bytesDone, long bytesTotal, string counts, TimeSpan elapsed, string speedNote)
    {
        if (!IsRunning) return;
        if (StopButton.IsEnabled) ProgressTitle.Text = title;
        Progress.Value = bytesTotal == 0 ? 0 : (double)bytesDone / bytesTotal;

        var details = bytesTotal == 0 ? counts : $"{Format.Bytes(bytesDone)} из {Format.Bytes(bytesTotal)} · {counts}";
        if (elapsed.TotalSeconds >= 5 && bytesDone > 0)
        {
            var speed = bytesDone / elapsed.TotalSeconds;
            details += $" · {Format.Bytes((long)speed)}/с{speedNote} · осталось примерно " +
                       Format.Duration(TimeSpan.FromSeconds((bytesTotal - bytesDone) / speed));
        }
        ProgressDetails.Text = details;
    }

    private void ShowResult(CollectResult result)
    {
        var stopped = result.Canceled || result.StopReason.Length > 0;
        var text = new StringBuilder();
        if (result.StopReason.Length > 0) text.Append(result.StopReason).Append("\n\n");
        text.Append($"Скопировано и сверено: {FilesText(result.FilesCopied)}, {Format.Bytes(result.BytesCopied)}\n");
        if (result.FilesAlreadyThere > 0) text.Append($"Уже лежали в архиве: {FilesText(result.FilesAlreadyThere)}\n");
        if (result.FilesRenamed > 0) text.Append($"Записаны с номером в скобках, потому что имя занято: {Format.Number(result.FilesRenamed)}\n");
        if (result.CopiesTaken > 0) text.Append($"Папки-копии изменились после сканирования и скопированы: {Format.Number(result.CopiesTaken)}\n");
        text.Append($"Время: {Format.Duration(result.Elapsed)}");

        if (result.Errors.Count > 0)
        {
            text.Append($"\n\nНе скопировано: {Format.Number(result.Errors.Count)}\n");
            text.AppendJoin("\n", result.Errors.Take(ErrorsInMessage));
            if (SaveErrors(result.Errors) is { } file) text.Append($"\n\nПолный список:\n{file}");
            text.Append("\n\nЗапустите копирование ещё раз: собранное не повторится, а эти файлы программа попробует снова.");
        }
        else if (stopped)
        {
            text.Append("\n\nЧтобы продолжить, нажмите «Начать копирование» снова.");
        }

        var title = result.Errors.Count > 0 ? "Скопировано не всё" :
            result.StopReason.Length > 0 ? "Копирование прервано" :
            result.Canceled ? "Копирование остановлено" : "Всё отмеченное собрано";
        _setStatus(title);
        if (stopped || result.Errors.Count > 0) Dialogs.Error(Owner, title, text.ToString());
        else Dialogs.Info(Owner, title, text.ToString());
    }

    private string? SaveErrors(List<string> errors)
    {
        try
        {
            var file = Path.Combine(_archive, CollectionJournal.FolderName, $"Ошибки {DateTime.Now:yyyy-MM-dd HH-mm-ss}.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllLines(file, errors, new UTF8Encoding(true));
            return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ------------------------------------------------------ проверка перед очисткой

    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        if (IsRunning || _planner is null || CurrentDisk is not { } disk) return;
        if (await FindDriveAsync(disk) is not { } drive) return;

        if (!Dialogs.Confirm(Owner, "Проверить диск перед очисткой?",
                $"Диск: {drive.Mount} {disk.Volume.ReferenceText}\nАрхив: {_archive}\n\n" +
                "Программа покажет, каких файлов этого диска нет в архиве. Собранные с него файлы она уже знает, " +
                "остальные нужно прочитать: это может занять несколько часов. На диске ничего не меняется." +
                (disk.LeftBytes > 0 ? $"\n\nОтмечено, но ещё не собрано: {Format.Bytes(disk.LeftBytes)}. Лучше сначала собрать." : ""),
                "Проверить"))
        {
            return;
        }

        _run = CheckAsync(disk, drive);
        await _run;
    }

    private async Task CheckAsync(CollectDisk disk, DriveRow drive)
    {
        IsChecking = true;
        var progress = new Progress<ArchiveCheckProgress>(value => ShowProgress(value.Title, value.BytesDone, value.BytesTotal,
            $"есть в архиве: {Format.Number(value.FilesFound)} · нет: {Format.Number(value.FilesMissing)}", value.Reading, ""));
        var result = await RunAsync($"Проверка диска: {disk.Volume.ReferenceText}", "Проверка прервана",
            token => ArchiveCheck.Run(drive.RootPath, disk.Volume.Serial, _archive, progress, token));

        if (result is not null && !_closing) ShowCheckResult(disk, result);
        await _refreshDrives();
    }

    private void ShowCheckResult(CollectDisk disk, ArchiveCheckResult result)
    {
        if (!result.IsComplete)
        {
            _setStatus("Проверка не закончена");
            Dialogs.Info(Owner, "Проверка не закончена",
                (result.StopReason.Length > 0 ? result.StopReason + "\n\n" : "") +
                "Очищать диск пока нельзя. Чтобы продолжить, нажмите «Проверить перед очисткой» снова: " +
                "уже прочитанные файлы второй раз не читаются.");
            return;
        }

        var groups = ArchiveCheck.Group(disk, result.Missing);
        string? report = null;
        try
        {
            report = ArchiveCheck.SaveReport(_archive, disk.Volume.ReferenceText, result, groups);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // отчёт не записался — итог всё равно виден в окне
        }

        var text = new StringBuilder($"Диск: {disk.Volume.ReferenceText}\n");
        if (result.AllFound)
        {
            text.Append($"Каждый файл этого диска есть в архиве: {FilesText(result.FilesFound)}, {Format.Bytes(result.BytesFound)}.\n");
        }
        else
        {
            text.Append($"Есть в архиве: {FilesText(result.FilesFound)}, {Format.Bytes(result.BytesFound)}\n");
            if (result.Missing.Count > 0)
            {
                text.Append($"Нет в архиве: {FilesText(result.Missing.Count)}, {Format.Bytes(result.Missing.Sum(f => f.Size))}\n\n");
                foreach (var group in groups.Take(GroupsInMessage))
                {
                    text.Append($"{group.Title} — {FilesText(group.Files.Count)}, {Format.Bytes(group.Bytes)}\n");
                }
                if (groups.Count > GroupsInMessage) text.Append($"…и ещё {CountText(groups.Count - GroupsInMessage)}\n");

                var collected = result.Missing.Count(f => f.WasCollected);
                if (collected > 0)
                {
                    text.Append($"\nИз них {FilesText(collected)} были собраны, но сейчас в архиве их нет. " +
                                "Так бывает, если вы удалили их как брак.\n");
                }
            }
            if (result.Errors.Count > 0) text.Append($"\nНе удалось прочитать: {Format.Number(result.Errors.Count)}\n");
        }
        if (result.Ignored > 0) text.Append($"\nНе учитывались служебные и пустые файлы: {Format.Number(result.Ignored)}\n");
        text.Append($"Время: {Format.Duration(result.Elapsed)}\n\n");
        text.Append(result.AllFound
            ? "Диск можно очищать, когда у архива есть вторая копия."
            : "Посмотрите список. Нужные файлы соберите и проверьте диск ещё раз.");

        var title = result.AllFound ? "Всё есть в архиве" : "В архиве есть не всё";
        _setStatus(title);
        if (report is null)
        {
            Dialogs.Info(Owner, title, text.ToString());
        }
        else if (Dialogs.Confirm(Owner, title, text.ToString(), result.AllFound ? "Открыть отчёт" : "Открыть список", cancelText: "Закрыть"))
        {
            try
            {
                Process.Start(new ProcessStartInfo(report) { UseShellExecute = true })?.Dispose();
            }
            catch (Exception ex) when (ex is Win32Exception or IOException)
            {
                Dialogs.Error(Owner, "Не удалось открыть список", ex.Message + "\n\n" + report);
            }
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        StopButton.IsEnabled = false;
        ProgressTitle.Text = "Останавливаю…";
        _cts?.Cancel();
    }
}
