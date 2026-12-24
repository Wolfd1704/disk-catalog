using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using DiskCatalog.Models;
using DiskCatalog.Services;
using DiskCatalog.Views;
using Microsoft.Win32;

namespace DiskCatalog;

public partial class MainWindow : Window
{
    private const int SearchLimit = 5000;
    private const int DuplicateLimit = 500;
    private const int IdenticalLimit = 1000;

    private readonly CatalogDatabase _db;
    private readonly ObservableCollection<DriveRow> _driveRows = new();
    private readonly ObservableCollection<VolumeRow> _volumeRows = new();
    private readonly List<VolumeRow> _catalogVolumes = new();
    private readonly ObservableCollection<DiskMatch> _searchDisks = new();
    private readonly ObservableCollection<DuplicateGroup> _duplicateGroups = new();
    private readonly ObservableCollection<DuplicateDetail> _duplicateDetails = new();
    private readonly ObservableCollection<IdenticalGroup> _identicalGroups = new();
    private readonly Dictionary<string, DriveRow> _mountedBySerial = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    private bool _loaded;
    private bool _scanning;
    private bool _busyTransfer;
    private long? _needSpaceBytes;
    private int _scanSession;
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _duplicatesCts;
    private CancellationTokenSource? _duplicateDetailsCts;
    private CancellationTokenSource? _identicalCts;
    private List<CollectionRow> _identicalPlan = new();

    public MainWindow(CatalogDatabase database)
    {
        InitializeComponent();
        _db = database;

        DrivesGrid.ItemsSource = _driveRows;
        CatalogGrid.ItemsSource = _volumeRows;
        DisksGrid.ItemsSource = _searchDisks;
        DuplicatesGrid.ItemsSource = _duplicateGroups;
        DuplicateDetailsGrid.ItemsSource = _duplicateDetails;
        IdenticalGrid.ItemsSource = _identicalGroups;
        CollectTab.Initialize(database, () => _scanning || _busyTransfer, text => StatusLeftText.Text = text,
            async () =>
            {
                await RefreshDrivesAsync();
                await RefreshCatalogAsync();
            });

        DbPathText.Text = "База: " + database.Path;
        DbPathServiceText.Text = database.Path;
        VersionText.Text = $"Каталогизатор дисков {typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "1.0"}";

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await RefreshDrivesAsync();
            await RefreshCatalogAsync();
            await UpdateStatsAsync();
        }
        catch (Exception ex)
        {
            Dialogs.Error(this, "Ошибка загрузки", ex.Message);
        }
        finally
        {
            _loaded = true;
            UpdateSearchPlaceholder();
        }
    }

    // ------------------------------------------------------------------ диски

    private async Task RefreshDrivesAsync()
    {
        await _refreshLock.WaitAsync();
        try
        {
            var selectedSerial = (DrivesGrid.SelectedItem as DriveRow)?.Serial;

            List<DriveRow> drives;
            Dictionary<string, VolumeStatus> statuses;
            try
            {
                drives = await Task.Run(DriveService.GetDrives);
                statuses = await Task.Run(_db.GetVolumeStatuses);
            }
            catch (Exception ex)
            {
                StatusLeftText.Text = "Не удалось обновить список дисков: " + ex.Message;
                return;
            }

            _mountedBySerial.Clear();
            _driveRows.Clear();

            foreach (var drive in drives)
            {
                if (!string.IsNullOrWhiteSpace(drive.Serial))
                {
                    if (statuses.TryGetValue(drive.Serial, out var status))
                    {
                        drive.CatalogText =
                            $"? {Format.Date(status.LastScanMs)} · {Format.Number(status.FolderCount)} папок";
                    }
                    else
                    {
                        drive.CatalogText = "не сканировался";
                    }

                    if (!_mountedBySerial.ContainsKey(drive.Serial))
                    {
                        _mountedBySerial[drive.Serial] = drive;
                    }
                }
                else
                {
                    drive.CatalogText = "серийный номер недоступен";
                }

                _driveRows.Add(drive);
            }

            DriveCountText.Text = Format.Number(_driveRows.Count);

            var connectedFree = _driveRows.Sum(d => d.FreeSpace);
            DrivesFreeText.Text = _driveRows.Count == 0
                ? ""
                : "· свободно " + Format.Bytes(connectedFree);
            DrivesFreeText.ToolTip = "Фактически свободно на всех подключённых сейчас дисках.";

            if (selectedSerial is not null)
            {
                DrivesGrid.SelectedItem = _driveRows.FirstOrDefault(d => d.Serial == selectedSerial);
            }

            if (DrivesGrid.SelectedItem is null && _driveRows.Count > 0)
            {
                DrivesGrid.SelectedIndex = 0;
            }

            ScanButton.IsEnabled = !_scanning;
        }
        finally
        {
            _refreshLock.Release();
        }

        await CollectTab.UpdateDrivesAsync(_driveRows);
    }

    private async Task RefreshCatalogAsync()
    {
        List<VolumeRow> volumes;
        try
        {
            volumes = await Task.Run(_db.ListVolumes);
        }
        catch (Exception ex)
        {
            StatusLeftText.Text = "Не удалось прочитать каталог: " + ex.Message;
            return;
        }

        var selectedId = (CatalogGrid.SelectedItem as VolumeRow)?.Id;
        _catalogVolumes.Clear();

        foreach (var volume in volumes)
        {
            if (_mountedBySerial.TryGetValue(volume.Serial, out var drive))
            {
                volume.Mount = drive.Mount;
                volume.ActualFreeBytes = drive.FreeSpace;
            }
            else
            {
                volume.Mount = "";
            }

            _catalogVolumes.Add(volume);
        }

        ApplyCatalogFilter(selectedId);
    }

    // ------------------------------------------------- подбор диска под объём

    private void ApplyCatalogFilter(long? selectedId = null)
    {
        if (selectedId is null)
        {
            selectedId = (CatalogGrid.SelectedItem as VolumeRow)?.Id;
        }

        IEnumerable<VolumeRow> rows = _catalogVolumes;
        if (_needSpaceBytes is long need)
        {
            rows = rows.Where(v => v.FreeBytes >= need)
                       .OrderBy(v => v.FreeBytes)
                       .ThenBy(v => v.DiskNo ?? int.MaxValue)
                       .ThenBy(v => v.Label, StringComparer.CurrentCultureIgnoreCase);
        }

        _volumeRows.Clear();
        foreach (var volume in rows)
        {
            _volumeRows.Add(volume);
        }

        if (selectedId is not null)
        {
            CatalogGrid.SelectedItem = _volumeRows.FirstOrDefault(v => v.Id == selectedId);
        }

        UpdateCatalogHeader();
    }

    private void UpdateCatalogHeader()
    {
        var totalFree = _catalogVolumes.Sum(v => v.FreeBytes);
        var totalSize = _catalogVolumes.Sum(v => v.SizeBytes);
        var estimated = _catalogVolumes.Count(v => v.FreeIsEstimated);

        var text = _catalogVolumes.Count == 0
            ? ""
            : $"· свободно {(estimated > 0 ? "≈ " : "")}{Format.Bytes(totalFree)} из {Format.Bytes(totalSize)}";

        if (_needSpaceBytes is long need)
        {
            text += $" · показано {Format.Number(_volumeRows.Count)} из {Format.Number(_catalogVolumes.Count)}";
        }

        CatalogFreeText.Text = text;
        CatalogFreeText.ToolTip = estimated > 0
            ? $"Сумма по всем дискам каталога. Для {Format.Number(estimated)} неподключённых " +
              "дисков свободное место оценено по последнему слепку."
            : "Фактически свободно на всех дисках каталога.";

        CatalogCountText.Text = $"· {Format.Number(_catalogVolumes.Count)}";

        if (_needSpaceBytes is long required)
        {
            var enough = _volumeRows.Count;
            ShowFitHint(
                enough == 0
                    ? $"Нет дисков, где свободно не меньше {Format.Bytes(required)}"
                    : $"Подходящих: {Format.Number(enough)} · свободно ≥ {Format.Bytes(required)}",
                warning: enough == 0);
        }
        else
        {
            ShowFitHint("Введите объём и нажмите «Подобрать»");
        }
    }

    private void ShowFitHint(string message, bool warning = false)
    {
        FitSummaryText.Text = message;
        FitSummaryText.Foreground = (Brush)FindResource(warning ? "WarningBrush" : "MutedBrush");
    }

    private void FindFitting_Click(object sender, RoutedEventArgs e)
    {
        var text = NeedSpaceBox.Text.Trim();
        if (text.Length == 0)
        {
            ClearFitFilter();
            StatusLeftText.Text = "Показаны все диски каталога";
            return;
        }

        if (!decimal.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out var value) &&
            !decimal.TryParse(text.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out value))
        {
            ShowFitHint("Введите число, например 500 или 1,5", warning: true);
            NeedSpaceBox.Focus();
            NeedSpaceBox.SelectAll();
            return;
        }

        if (value <= 0)
        {
            ShowFitHint("Объём должен быть больше нуля", warning: true);
            NeedSpaceBox.Focus();
            NeedSpaceBox.SelectAll();
            return;
        }

        const decimal gigabyte = 1024m * 1024m * 1024m;
        var bytes = value * (NeedUnitTb.IsChecked == true ? gigabyte * 1024m : gigabyte);
        if (bytes > long.MaxValue)
        {
            ShowFitHint("Слишком большой объём", warning: true);
            return;
        }

        _needSpaceBytes = (long)bytes;
        ApplyCatalogFilter();
        StatusLeftText.Text =
            $"Подобраны диски со свободным местом от {Format.Bytes(_needSpaceBytes.Value)}";
    }

    private void ShowAllDisks_Click(object sender, RoutedEventArgs e)
    {
        ClearFitFilter();
        StatusLeftText.Text = "Показаны все диски каталога";
    }

    private void ClearFitFilter()
    {
        _needSpaceBytes = null;
        NeedSpaceBox.Clear();
        if (_loaded) ApplyCatalogFilter();
    }

    private void NeedSpaceBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            FindFitting_Click(sender, e);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            ClearFitFilter();
            StatusLeftText.Text = "Показаны все диски каталога";
        }
    }

    private async void RefreshDrives_Click(object sender, RoutedEventArgs e)
    {
        await RefreshDrivesAsync();
        await RefreshCatalogAsync();
        StatusLeftText.Text = "Список дисков обновлён";
    }

    // -------------------------------------------------------------- сканирование

    private async void ScanButton_Click(object sender, RoutedEventArgs e) => await StartScanAsync();

    private async void DrivesGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!_scanning && DrivesGrid.SelectedItem is DriveRow &&
            FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject) is not null)
        {
            await StartScanAsync();
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private async Task StartScanAsync()
    {
        if (_scanning || _busyTransfer) return;
        if (CollectTab.IsRunning)
        {
            Dialogs.Info(this, "Вкладка «Сбор архива» занята", "Дождитесь окончания копирования или проверки либо остановите их на вкладке «Сбор архива».");
            return;
        }

        if (DrivesGrid.SelectedItem is not DriveRow drive)
        {
            Dialogs.Info(this, "Диск не выбран", "Выберите диск в списке подключённых дисков.");
            return;
        }

        if (string.IsNullOrWhiteSpace(drive.Serial))
        {
            Dialogs.Error(this, "Серийный номер недоступен",
                "Не удалось прочитать серийный номер тома. Такой носитель нельзя надёжно опознать в каталоге, сканирование отменено.");
            return;
        }

        VolumeRow? existing = null;
        try
        {
            existing = await Task.Run(() => _db.GetVolumeBySerial(drive.Serial));
        }
        catch (Exception ex)
        {
            Dialogs.Error(this, "Ошибка базы данных", ex.Message);
            return;
        }

        if (existing is not null)
        {
            var message =
                $"Слепок этого носителя уже есть в каталоге.\n\n" +
                $"Метка: {existing.LabelText}\n" +
                $"Серийный номер: {existing.Serial}\n" +
                $"Последний слепок: {existing.LastScanText}\n" +
                $"Папок: {Format.Number(existing.FolderCount)}\n\n" +
                "Новый слепок заменит предыдущий только после успешного завершения. " +
                "Если сканирование остановить, старые данные сохранятся.";

            if (!Dialogs.Confirm(this, "Обновить слепок диска?", message, "Сканировать"))
            {
                return;
            }

            if (existing.SizeBytes > 0 && drive.TotalSize > 0)
            {
                var difference = Math.Abs(existing.SizeBytes - drive.TotalSize);
                if (difference > Math.Max(2L * 1024 * 1024 * 1024, drive.TotalSize / 50))
                {
                    var warning =
                        $"У подключённого диска тот же серийный номер, но другой объём.\n\n" +
                        $"В каталоге: {Format.Bytes(existing.SizeBytes)}\n" +
                        $"Сейчас: {Format.Bytes(drive.TotalSize)}\n\n" +
                        "Возможно, это клон или переразмеченный носитель. Продолжить как тот же диск?";

                    if (!Dialogs.Confirm(this, "Возможен другой носитель", warning,
                            "Продолжить", danger: true))
                    {
                        return;
                    }
                }
            }
        }

        _scanning = true;
        var session = ++_scanSession;
        ResetScanStats();
        SetScanningUi(true);

        ScanTitleText.Text = $"Сканирование: {drive.Mount} · {drive.LabelText}";
        ScanStatusText.Text = "Идёт сканирование…";
        ScanCurrentPathText.Text = drive.RootPath;
        StatusLeftText.Text = "Сканирование: " + drive.RootPath;

        long scanId = 0;
        long volumeId = 0;

        try
        {
            volumeId = await Task.Run(() => _db.UpsertVolume(drive));
            scanId = await Task.Run(() => _db.StartScan(volumeId));

            _scanCts = new CancellationTokenSource();
            var cancellationToken = _scanCts.Token;

            var options = new ScanOptions
            {
                SkipHiddenSystem = SkipHiddenCheck.IsChecked == true,
                SkipReparse = SkipReparseCheck.IsChecked == true
            };

            var progress = new Progress<ScanProgress>(value =>
            {
                if (!_scanning || session != _scanSession) return;
                ScanCurrentPathText.Text = value.CurrentPath;
                ScanFoldersText.Text = Format.Number(value.FolderCount);
                ScanFilesText.Text = Format.Number(value.FileCount);
                ScanBytesText.Text = Format.Bytes(value.TotalBytes);
                ScanErrorsText.Text = Format.Number(value.ErrorCount);
                ScanElapsedText.Text = Format.Duration(value.Elapsed);
            });

            var scanner = new VolumeScanner(_db);
            var result = await Task.Run(
                () => scanner.Scan(drive.RootPath, scanId, volumeId, options, progress, cancellationToken),
                cancellationToken);

            await Task.Run(() => _db.FinishScan(scanId, volumeId, result));

            ScanProgress.IsIndeterminate = false;
            ScanStatusText.Text = "Готово · " + Format.Duration(result.Elapsed);
            ScanElapsedText.Text = Format.Duration(result.Elapsed);
            ScanCurrentPathText.Text =
                $"Слепок сохранён: {Format.Number(result.FolderCount)} папок, " +
                $"{Format.Number(result.FileCount)} файлов, {Format.Bytes(result.TotalBytes)}";
            StatusLeftText.Text = "Слепок диска сохранён";
            ClearIdentical("Данные обновлены. Запустите поиск заново.");
            await CollectTab.InvalidateAsync();
        }
        catch (OperationCanceledException)
        {
            if (scanId != 0)
            {
                try { await Task.Run(() => _db.AbortScan(scanId)); } catch { }
            }

            ResetScanStats();
            ScanStatusText.Text = "Остановлено — данные не сохранены";
            ScanCurrentPathText.Text = "Незавершённый слепок отброшен, прежние данные диска не изменены";
            ScanTitleText.Text = "Сканирование не запущено";
            StatusLeftText.Text = "Сканирование остановлено";
        }
        catch (Exception ex)
        {
            if (scanId != 0)
            {
                try { await Task.Run(() => _db.AbortScan(scanId)); } catch { }
            }

            ResetScanStats();
            ScanStatusText.Text = "Ошибка сканирования";
            ScanCurrentPathText.Text = ex.Message;
            ScanTitleText.Text = "Сканирование не запущено";
            StatusLeftText.Text = "Ошибка сканирования";
            Dialogs.Error(this, "Ошибка сканирования", ex.Message);
        }
        finally
        {
            _scanSession++;
            _scanning = false;
            _scanCts?.Dispose();
            _scanCts = null;
            ScanProgress.IsIndeterminate = false;
            SetScanningUi(false);

            await RefreshDrivesAsync();
            await RefreshCatalogAsync();
            await UpdateStatsAsync();
        }
    }

    private void StopScan_Click(object sender, RoutedEventArgs e)
    {
        if (!_scanning) return;
        ScanStatusText.Text = "Останавливаю…";
        StopButton.IsEnabled = false;
        try { _scanCts?.Cancel(); } catch { }
    }

    private void SetScanningUi(bool scanning)
    {
        ScanProgress.IsIndeterminate = scanning;
        ScanButton.IsEnabled = !scanning && !_busyTransfer;
        RefreshDrivesButton.IsEnabled = !scanning && !_busyTransfer;
        StopButton.IsEnabled = scanning;
        DrivesGrid.IsEnabled = !scanning && !_busyTransfer;
        BackupButton.IsEnabled = !scanning && !_busyTransfer;
        ImportButton.IsEnabled = !scanning && !_busyTransfer;
        AssignNumbersButton.IsEnabled = !scanning && !_busyTransfer;
        EditVolumeButton.IsEnabled = !scanning && !_busyTransfer;
        RemoveVolumeButton.IsEnabled = !scanning && !_busyTransfer;
        VacuumButton.IsEnabled = !scanning && !_busyTransfer;
        DeleteAllButton.IsEnabled = !scanning && !_busyTransfer;
    }

    private void ResetScanStats()
    {
        ScanFoldersText.Text = "0";
        ScanFilesText.Text = "0";
        ScanBytesText.Text = "0 Б";
        ScanErrorsText.Text = "0";
        ScanElapsedText.Text = "";
    }

    // ---------------------------------------------------------------- каталог

    private async void CatalogGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_scanning || _busyTransfer) return;
        if (CatalogGrid.SelectedItem is VolumeRow volume &&
            FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject) is not null)
        {
            await EditVolumeAsync(volume);
        }
    }

    private async void EditVolume_Click(object sender, RoutedEventArgs e)
    {
        if (_scanning)
        {
            Dialogs.Info(this, "Идёт сканирование", "Измените свойства диска после окончания сканирования.");
            return;
        }

        if (CatalogGrid.SelectedItem is not VolumeRow volume)
        {
            Dialogs.Info(this, "Диск не выбран", "Выберите диск в таблице «Диски в каталоге».");
            return;
        }

        await EditVolumeAsync(volume);
    }

    private async Task EditVolumeAsync(VolumeRow volume)
    {
        var dialog = new VolumeEditWindow(volume)
        {
            Owner = this,
            ValidateNumber = number =>
            {
                if (number is null) return null;
                try
                {
                    var owner = _db.GetDiskNumberOwner(number.Value, volume.Id);
                    return owner is null
                        ? null
                        : $"Номер {number.Value} уже присвоен диску «{owner}». Выберите другой номер.";
                }
                catch (Exception ex)
                {
                    return "Не удалось проверить номер: " + ex.Message;
                }
            }
        };
        if (dialog.ShowDialog() != true) return;

        try
        {
            await Task.Run(() =>
                _db.UpdateVolumeDetails(volume.Id, dialog.DiskNo, dialog.Description, dialog.Comment));
        }
        catch (Exception ex)
        {
            Dialogs.Error(this, "Не удалось сохранить свойства", ex.Message);
            return;
        }

        await RefreshCatalogAsync();
        await UpdateStatsAsync();
        if (SearchBox.Text.Trim().Length > 0) await RunSearchAsync();
        StatusLeftText.Text = "Свойства диска сохранены";
    }

    private async void AssignNumbers_Click(object sender, RoutedEventArgs e)
    {
        if (_busyTransfer) return;
        if (_scanning)
        {
            Dialogs.Info(this, "Идёт сканирование", "Присвойте номера после окончания сканирования.");
            return;
        }

        if (!Dialogs.Confirm(this, "Присвоить номера?",
                "Всем дискам без номера будут присвоены свободные номера по порядку.\n\n" +
                "Уже заданные номера не изменяются.", "Присвоить"))
        {
            return;
        }

        try
        {
            var assigned = await Task.Run(_db.AssignMissingNumbers);
            await RefreshCatalogAsync();
            if (SearchBox.Text.Trim().Length > 0) await RunSearchAsync();

            if (assigned == 0)
            {
                Dialogs.Info(this, "Номера не нужны", "У всех дисков в каталоге уже есть номера.");
            }
            else
            {
                Dialogs.Info(this, "Готово", $"Присвоено номеров: {Format.Number(assigned)}.");
            }
            StatusLeftText.Text = assigned == 0 ? "Все диски уже пронумерованы" : "Номера дисков присвоены";
        }
        catch (Exception ex)
        {
            Dialogs.Error(this, "Ошибка нумерации", ex.Message);
        }
    }

    private async void RemoveVolume_Click(object sender, RoutedEventArgs e)
    {
        if (_busyTransfer) return;
        if (_scanning)
        {
            Dialogs.Info(this, "Идёт сканирование", "Сначала остановите сканирование.");
            return;
        }

        if (CatalogGrid.SelectedItem is not VolumeRow volume)
        {
            Dialogs.Info(this, "Диск не выбран", "Выберите диск в таблице «Диски в каталоге».");
            return;
        }

        var title = volume.DiskNo is > 0
            ? $"№{volume.DiskNo} · {volume.DiskTitle}"
            : volume.DiskTitle;
        var message =
            $"Удалить из каталога диск «{title}» ({volume.Serial})?\n\n" +
            $"Будет удалено папок: {Format.Number(volume.FolderCount)}.\n" +
            "Сами файлы на носителе не затрагиваются. Чтобы вернуть диск в каталог, его нужно отсканировать заново.";

        if (!Dialogs.Confirm(this, "Удалить диск из каталога?", message,
                "Удалить", danger: true)) return;

        try
        {
            await Task.Run(() => _db.RemoveVolume(volume.Id));
            StatusLeftText.Text = "Диск удалён из каталога";
            ClearIdentical("Данные обновлены. Запустите поиск заново.");
            await CollectTab.InvalidateAsync();
            await RefreshDrivesAsync();
            await RefreshCatalogAsync();
            await UpdateStatsAsync();
        }
        catch (Exception ex)
        {
            Dialogs.Error(this, "Ошибка удаления", ex.Message);
        }
    }

    // ------------------------------------------------------------------ поиск

    private async void SearchButton_Click(object sender, RoutedEventArgs e) => await RunSearchAsync();

    private async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await RunSearchAsync();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            SearchBox.Clear();
            ClearSearch();
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateSearchPlaceholder();
        if (_loaded && SearchBox.Text.Length == 0)
        {
            ClearSearch();
        }
    }

    private void SearchBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) =>
        UpdateSearchPlaceholder();

    private void SearchBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) =>
        UpdateSearchPlaceholder();

    private void UpdateSearchPlaceholder()
    {
        if (SearchPlaceholder is null || SearchBox is null) return;
        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 && !SearchBox.IsKeyboardFocused
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void SearchMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        if (SearchBox.Text.Trim().Length > 0)
        {
            _ = RunSearchAsync();
        }
    }

    private SearchMode CurrentSearchMode()
    {
        if (ModeStarts.IsChecked == true) return SearchMode.StartsWith;
        if (ModeExact.IsChecked == true) return SearchMode.Exact;
        if (ModePath.IsChecked == true) return SearchMode.Path;
        return SearchMode.Contains;
    }

    private async Task RunSearchAsync()
    {
        var query = SearchBox.Text.Trim();
        if (query.Length == 0)
        {
            ClearSearch();
            return;
        }

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _searchCts = cts;

        SearchButton.IsEnabled = false;
        SearchSummary.Text = "Поиск…";
        SearchEmptyText.Visibility = Visibility.Collapsed;
        StatusLeftText.Text = "Поиск: " + query;

        try
        {
            var mode = CurrentSearchMode();
            var result = await Task.Run(() => _db.Search(query, mode, SearchLimit, cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;

            BuildSearchResults(query, result);
            StatusLeftText.Text = "Поиск завершён";
        }
        catch (OperationCanceledException)
        {
            // устаревший запрос
        }
        catch (Exception ex)
        {
            SearchSummary.Text = "Ошибка поиска";
            Dialogs.Error(this, "Ошибка поиска", ex.Message);
            StatusLeftText.Text = "Ошибка поиска";
        }
        finally
        {
            if (ReferenceEquals(_searchCts, cts))
            {
                SearchButton.IsEnabled = true;
            }
        }
    }

    private void BuildSearchResults(string query, SearchResult result)
    {
        _searchDisks.Clear();

        var groups = result.Hits
            .GroupBy(hit => hit.VolumeId)
            .Select(group =>
            {
                var first = group.First();
                var prefix = PathPrefix(first.Serial, first.VolumeLabel);
                foreach (var hit in group)
                {
                    hit.DisplayPath = prefix + hit.RelativePath;
                }

                var hits = group.OrderByDescending(h => h.SizeBytes).ToList();
                var mounted = _mountedBySerial.TryGetValue(first.Serial, out var drive);
                var label = string.IsNullOrWhiteSpace(first.VolumeLabel) ? "Без метки" : first.VolumeLabel;
                var displayName = string.IsNullOrWhiteSpace(first.Description) ? label : first.Description;
                var numberPrefix = first.DiskNo is > 0 ? $"№{first.DiskNo} · " : "";

                var subtitleParts = new List<string>();
                if (mounted) subtitleParts.Add(drive!.Mount);
                if (!string.IsNullOrWhiteSpace(first.Description)) subtitleParts.Add(label);
                subtitleParts.Add(first.Serial);
                if (!mounted) subtitleParts.Add("не подключён");
                subtitleParts.Add(
                    $"{Format.Number(hits.Count)} {Plural(hits.Count, "совпадение", "совпадения", "совпадений")}");

                return new DiskMatch
                {
                    VolumeId = first.VolumeId,
                    Title = numberPrefix + displayName,
                    Subtitle = string.Join(" · ", subtitleParts),
                    FolderCount = hits.Count,
                    TotalSizeBytes = hits.Sum(h => h.SizeBytes),
                    Hits = hits
                };
            })
            .OrderByDescending(match => match.FolderCount)
            .ThenBy(match => match.Title, StringComparer.CurrentCulture)
            .ToList();

        foreach (var group in groups) _searchDisks.Add(group);

        SearchDisksCount.Text = groups.Count > 0 ? $"· {Format.Number(groups.Count)}" : "";

        if (groups.Count == 0)
        {
            SearchSummary.Text = $"По запросу «{query}» ничего не найдено";
            SearchEmptyText.Visibility = Visibility.Visible;
            FoldersGrid.ItemsSource = null;
            FoldersHeader.Text = "Папки";
        }
        else
        {
            var suffix = result.Truncated ? $" · показаны первые {Format.Number(SearchLimit)}" : "";
            SearchSummary.Text =
                $"Найдено {Format.Number(result.Hits.Count)} " +
                $"{Plural(result.Hits.Count, "папка", "папки", "папок")} на " +
                $"{Format.Number(groups.Count)} {Plural(groups.Count, "диске", "дисках", "дисках")}{suffix}";
            SearchEmptyText.Visibility = Visibility.Collapsed;
            DisksGrid.SelectedIndex = 0;
        }
    }

    private void DisksGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DisksGrid.SelectedItem is not DiskMatch match)
        {
            FoldersGrid.ItemsSource = null;
            FoldersHeader.Text = "Папки";
            return;
        }

        FoldersGrid.ItemsSource = match.Hits;
        FoldersHeader.Text = $"Папки · {Format.Number(match.FolderCount)}";
    }

    private void ClearSearch()
    {
        _searchCts?.Cancel();
        _searchDisks.Clear();
        FoldersGrid.ItemsSource = null;
        SearchDisksCount.Text = "";
        SearchSummary.Text = "Введите запрос и нажмите Enter";
        SearchEmptyText.Visibility = Visibility.Collapsed;
        FoldersHeader.Text = "Папки";
    }

    // ----------------------------------------------------------------- повторы

    private async void FindDuplicates_Click(object sender, RoutedEventArgs e)
    {
        if (_scanning)
        {
            Dialogs.Info(this, "Идёт сканирование",
                "Дождитесь окончания сканирования: анализ повторов читает те же данные.");
            return;
        }

        _duplicatesCts?.Cancel();
        _duplicatesCts?.Dispose();
        var cts = new CancellationTokenSource();
        _duplicatesCts = cts;

        FindDuplicatesButton.IsEnabled = false;
        DuplicatesSummary.Text = "Анализ… Это может занять несколько секунд.";
        DuplicatesEmptyText.Visibility = Visibility.Collapsed;
        StatusLeftText.Text = "Поиск повторяющихся папок…";

        try
        {
            var (groups, truncated) = await Task.Run(() => _db.FindDuplicates(DuplicateLimit, cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;

            _duplicateGroups.Clear();
            _duplicateDetails.Clear();
            foreach (var group in groups) _duplicateGroups.Add(group);

            var totalFolders = groups.Sum(g => (long)g.FolderCount);
            var totalSize = groups.Sum(g => g.TotalSizeBytes);
            var suffix = truncated ? $" · показаны первые {Format.Number(DuplicateLimit)}" : "";

            DuplicatesSummary.Text = groups.Count == 0
                ? "Повторов не найдено"
                : $"Групп: {Format.Number(groups.Count)} · папок: {Format.Number(totalFolders)} · " +
                  $"суммарный объём: {Format.Bytes(totalSize)}{suffix}";

            DuplicatesEmptyText.Visibility = groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            DuplicateDetailsHeader.Text = "Где встречается";

            if (groups.Count > 0)
            {
                DuplicatesGrid.SelectedIndex = 0;
                StatusLeftText.Text = "Анализ повторов завершён";
            }
            else
            {
                DuplicatesGrid.SelectedItem = null;
                StatusLeftText.Text = "Повторов не найдено";
            }
        }
        catch (OperationCanceledException)
        {
            // устаревший запрос
        }
        catch (Exception ex)
        {
            DuplicatesSummary.Text = "Ошибка анализа";
            Dialogs.Error(this, "Ошибка анализа повторов", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_duplicatesCts, cts))
            {
                FindDuplicatesButton.IsEnabled = true;
            }
        }
    }

    private async void DuplicatesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _duplicateDetailsCts?.Cancel();
        _duplicateDetailsCts?.Dispose();
        _duplicateDetailsCts = null;
        _duplicateDetails.Clear();

        if (DuplicatesGrid.SelectedItem is not DuplicateGroup group)
        {
            DuplicateDetailsHeader.Text = "Где встречается";
            return;
        }

        var cts = new CancellationTokenSource();
        _duplicateDetailsCts = cts;
        DuplicateDetailsHeader.Text = $"Где встречается «{group.Name}»";
        DuplicateDetailsHeader.ToolTip = group.Name;

        try
        {
            var details = await Task.Run(
                () => _db.GetDuplicateDetails(group.NameNorm, 1000, cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;

            foreach (var detail in details)
            {
                detail.DisplayPath = PathPrefix(detail.Serial, detail.VolumeTitle) + detail.DisplayPath;
                var mounted = _mountedBySerial.TryGetValue(detail.Serial, out var drive);
                var label = string.IsNullOrWhiteSpace(detail.VolumeTitle) ? "Без метки" : detail.VolumeTitle;
                _duplicateDetails.Add(new DuplicateDetail
                {
                    VolumeTitle = mounted ? $"{drive!.Mount} · {label}" : label,
                    Serial = detail.Serial,
                    DiskNo = detail.DiskNo,
                    Description = detail.Description,
                    DisplayPath = detail.DisplayPath,
                    SizeBytes = detail.SizeBytes,
                    FilesTotal = detail.FilesTotal,
                    ModifiedMs = detail.ModifiedMs
                });
            }
        }
        catch (OperationCanceledException)
        {
            // выбрана другая строка
        }
        catch (Exception ex)
        {
            Dialogs.Error(this, "Ошибка чтения деталей", ex.Message);
        }
    }

    // -------------------------------------------------------- одинаковые папки

    private async void FindIdentical_Click(object sender, RoutedEventArgs e)
    {
        if (_scanning)
        {
            Dialogs.Info(this, "Идёт сканирование",
                "Дождитесь окончания сканирования: анализ читает те же данные.");
            return;
        }

        ClearIdentical("Анализ… Это может занять несколько секунд.");
        var cts = new CancellationTokenSource();
        _identicalCts = cts;
        var token = cts.Token;
        FindIdenticalButton.IsEnabled = false;
        StatusLeftText.Text = "Поиск одинаковых папок…";

        try
        {
            var analysis = await Task.Run(() =>
                IdenticalFolderFinder.Analyze(_db.LoadFolders(token), _db.ListVolumes(), token), token);
            if (token.IsCancellationRequested) return;

            _identicalPlan = analysis.Plan;
            SavePlanButton.IsEnabled = analysis.Plan.Count > 0;
            foreach (var group in analysis.Groups.Take(IdenticalLimit)) _identicalGroups.Add(group);

            var suffix = analysis.Groups.Count > IdenticalLimit
                ? $" · показаны первые {Format.Number(IdenticalLimit)}, в списке сбора — все"
                : "";
            IdenticalSummary.Text = analysis.Groups.Count == 0
                ? "Одинаковых папок не найдено"
                : $"Групп: {Format.Number(analysis.Groups.Count)} · всего в каталоге: {Format.Bytes(analysis.TotalBytes)} · " +
                  $"лишние копии: {Format.Bytes(analysis.ExtraBytes)} · " +
                  $"без повторов: {Format.Bytes(analysis.UniqueBytes)}{suffix}";

            IdenticalEmptyText.Visibility = analysis.Groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            StatusLeftText.Text = analysis.Groups.Count == 0 ? "Одинаковых папок не найдено" : "Поиск одинаковых папок завершён";
            if (_identicalGroups.Count > 0) IdenticalGrid.SelectedIndex = 0;
        }
        catch (OperationCanceledException)
        {
            // данные каталога изменились во время анализа
        }
        catch (Exception ex)
        {
            IdenticalSummary.Text = "Ошибка анализа";
            StatusLeftText.Text = "Ошибка поиска одинаковых папок";
            Dialogs.Error(this, "Ошибка поиска одинаковых папок", ex.Message);
        }
        finally
        {
            FindIdenticalButton.IsEnabled = true;
        }
    }

    private void IdenticalGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IdenticalGrid.SelectedItem is not IdenticalGroup group)
        {
            IdenticalCopiesHeader.Text = "Где лежит";
            IdenticalCopiesGrid.ItemsSource = null;
            return;
        }

        foreach (var copy in group.Copies)
        {
            var volume = copy.Volume;
            copy.DisplayPath = PathPrefix(volume.Serial, volume.Label) + copy.RelativePath;
            copy.DiskTitle = string.IsNullOrWhiteSpace(volume.Description) &&
                             _mountedBySerial.TryGetValue(volume.Serial, out var drive)
                ? $"{drive.Mount} · {volume.DiskTitle}"
                : volume.DiskTitle;
        }

        IdenticalCopiesHeader.Text = $"Где лежит «{group.Name}» · файлов: {Format.Number(group.FilesTotal)}";
        IdenticalCopiesHeader.ToolTip = group.Path;
        IdenticalCopiesGrid.ItemsSource = group.Copies;
    }

    private async void SavePlan_Click(object sender, RoutedEventArgs e)
    {
        var plan = _identicalPlan;
        if (plan.Count == 0) return;

        var dialog = new SaveFileDialog
        {
            Title = "Сохранить список сбора",
            Filter = "Таблица для Excel (*.csv)|*.csv|Все файлы (*.*)|*.*",
            DefaultExt = ".csv",
            AddExtension = true,
            FileName = $"Список сбора {DateTime.Now:yyyy-MM-dd}.csv"
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            await Task.Run(() => IdenticalFolderFinder.SavePlan(dialog.FileName, plan));
            StatusLeftText.Text = "Список сбора сохранён";
            Dialogs.Info(this, "Список сохранён",
                $"Файл:\n{dialog.FileName}\n\n" +
                $"Строк: {Format.Number(plan.Count)}. Откройте его в Excel и отфильтруйте по номеру диска: " +
                "«Взять» — копировать, «Пропустить» — копия, которая берётся с другого диска.");
        }
        catch (Exception ex)
        {
            Dialogs.Error(this, "Не удалось сохранить список", ex.Message);
        }
    }

    /// <summary>Результат относится к прежним данным каталога, поэтому после их изменения сбрасывается.</summary>
    private void ClearIdentical(string message)
    {
        _identicalCts?.Cancel();
        _identicalCts?.Dispose();
        _identicalCts = null;
        _identicalGroups.Clear();
        _identicalPlan = new List<CollectionRow>();
        SavePlanButton.IsEnabled = false;
        IdenticalSummary.Text = message;
        IdenticalEmptyText.Visibility = Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ сервис

    private async void Backup_Click(object sender, RoutedEventArgs e)
    {
        if (_busyTransfer) return;
        if (_scanning)
        {
            Dialogs.Info(this, "Идёт сканирование", "Сохраните копию после окончания сканирования.");
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Сохранить копию базы",
            Filter = "База каталога (*.db)|*.db|Все файлы (*.*)|*.*",
            DefaultExt = ".db",
            AddExtension = true,
            FileName = $"catalog-{Environment.MachineName}-{DateTime.Now:yyyy-MM-dd}.db"
        };
        if (dialog.ShowDialog(this) != true) return;

        SetTransferBusy(true);
        StatusLeftText.Text = "Сохранение копии базы…";
        try
        {
            await Task.Run(() => _db.BackupTo(dialog.FileName));
            StatusLeftText.Text = "Копия базы сохранена";
            Dialogs.Info(this, "Копия сохранена",
                $"Файл:\n{dialog.FileName}\n\n" +
                "Его можно записать на USB-флешку и перенести на другой компьютер.");
        }
        catch (Exception ex)
        {
            StatusLeftText.Text = "Ошибка сохранения копии";
            Dialogs.Error(this, "Не удалось сохранить копию базы", ex.Message);
        }
        finally
        {
            SetTransferBusy(false);
        }
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        if (_scanning)
        {
            Dialogs.Info(this, "Идёт сканирование",
                "Дождитесь окончания сканирования: импорт изменяет те же данные.");
            return;
        }

        if (_busyTransfer) return;

        var dialog = new OpenFileDialog
        {
            Title = "Импортировать базы с других компьютеров",
            Filter = "База каталога (*.db)|*.db|Все файлы (*.*)|*.*",
            DefaultExt = ".db",
            CheckFileExists = true,
            Multiselect = true
        };
        if (dialog.ShowDialog(this) != true) return;

        var message =
            $"Объединить в текущую базу данные из файлов: {dialog.FileNames.Length}?\n\n" +
            "Диски сопоставляются по серийному номеру тома. Более новый слепок заменяет старый. " +
            "Описание и комментарий не затираются, диски без номера получают свободные номера.\n\n" +
            "Перед импортом рекомендуется сохранить копию текущей базы.";
        if (!Dialogs.Confirm(this, "Импортировать данные?",
                message, "Импортировать")) return;

        var aggregate = new ImportResult();
        var processed = 0;

        SetTransferBusy(true);
        StatusLeftText.Text = "Импорт баз…";
        try
        {
            await Task.Run(() =>
            {
                foreach (var file in dialog.FileNames)
                {
                    var result = _db.ImportFrom(file);
                    aggregate.Added += result.Added;
                    aggregate.Updated += result.Updated;
                    aggregate.Skipped += result.Skipped;
                    aggregate.NumbersAssigned += result.NumbersAssigned;
                    processed++;
                }
            });

            ClearSearch();
            _duplicateGroups.Clear();
            _duplicateDetails.Clear();
            DuplicatesSummary.Text = "Данные обновлены. Запустите анализ повторов заново.";
            ClearIdentical("Данные обновлены. Запустите поиск заново.");
            await CollectTab.InvalidateAsync();
            DuplicatesEmptyText.Visibility = Visibility.Collapsed;

            await RefreshDrivesAsync();
            await RefreshCatalogAsync();
            await UpdateStatsAsync();

            StatusLeftText.Text = "Импорт завершён";
            Dialogs.Info(this, "Импорт завершён",
                $"Файлов обработано: {Format.Number(processed)}\n" +
                $"Добавлено дисков: {Format.Number(aggregate.Added)}\n" +
                $"Обновлено слепков: {Format.Number(aggregate.Updated)}\n" +
                $"Пропущено (в основной базе новее): {Format.Number(aggregate.Skipped)}\n" +
                $"Присвоено номеров: {Format.Number(aggregate.NumbersAssigned)}");
        }
        catch (Exception ex)
        {
            StatusLeftText.Text = "Ошибка импорта";
            var partial = processed > 0
                ? $"\n\nУспешно обработано файлов до ошибки: {processed}. " +
                  "Уже импортированные данные сохранены."
                : "";
            Dialogs.Error(this, "Ошибка импорта", ex.Message + partial);
            await RefreshDrivesAsync();
            await RefreshCatalogAsync();
            await UpdateStatsAsync();
        }
        finally
        {
            SetTransferBusy(false);
        }
    }

    private void SetTransferBusy(bool busy)
    {
        _busyTransfer = busy;
        BackupButton.IsEnabled = !busy && !_scanning;
        ImportButton.IsEnabled = !busy && !_scanning;
        AssignNumbersButton.IsEnabled = !busy && !_scanning;
        EditVolumeButton.IsEnabled = !busy && !_scanning;
        RemoveVolumeButton.IsEnabled = !busy && !_scanning;
        ScanButton.IsEnabled = !busy && !_scanning;
        RefreshDrivesButton.IsEnabled = !busy && !_scanning;
        DrivesGrid.IsEnabled = !busy && !_scanning;
        VacuumButton.IsEnabled = !busy && !_scanning;
        DeleteAllButton.IsEnabled = !busy && !_scanning;
    }

    private async void Vacuum_Click(object sender, RoutedEventArgs e)
    {
        if (_busyTransfer) return;
        if (_scanning)
        {
            Dialogs.Info(this, "Идёт сканирование", "Сожмите базу после окончания сканирования.");
            return;
        }

        if (!Dialogs.Confirm(this, "Сжать базу?",
                "Файл базы будет перестроен и уплотнён. На большом каталоге это может занять несколько минут. Продолжить?",
                "Сжать"))
        {
            return;
        }

        StatusLeftText.Text = "Сжатие базы…";
        try
        {
            await Task.Run(_db.Vacuum);
            await UpdateStatsAsync();
            StatusLeftText.Text = "База сжата";
            Dialogs.Info(this, "Готово", "База данных уплотнена.");
        }
        catch (Exception ex)
        {
            StatusLeftText.Text = "Ошибка сжатия";
            Dialogs.Error(this, "Ошибка сжатия базы", ex.Message);
        }
    }

    private async void DeleteAll_Click(object sender, RoutedEventArgs e)
    {
        if (_busyTransfer) return;
        if (_scanning)
        {
            Dialogs.Info(this, "Идёт сканирование", "Сначала остановите сканирование.");
            return;
        }

        var stats = await Task.Run(_db.GetStats);
        var message =
            $"Удалить ВСЕ данные каталога?\n\n" +
            $"Дисков: {Format.Number(stats.VolumeCount)}\n" +
            $"Папок: {Format.Number(stats.FolderCount)}\n\n" +
            "Файлы на носителях не затрагиваются, но каталог придётся создавать заново.";

        if (!Dialogs.Confirm(this, "Удалить все данные?", message,
                "Удалить всё", danger: true)) return;

        try
        {
            StatusLeftText.Text = "Удаление данных каталога…";
            await Task.Run(_db.DeleteAllData);
            ClearSearch();
            _needSpaceBytes = null;
            NeedSpaceBox.Clear();
            _duplicateGroups.Clear();
            _duplicateDetails.Clear();
            DuplicatesSummary.Text = "Данные удалены. Запустите анализ заново.";
            ClearIdentical("Данные удалены. Запустите поиск заново.");
            await CollectTab.InvalidateAsync();
            await RefreshDrivesAsync();
            await RefreshCatalogAsync();
            await UpdateStatsAsync();
            StatusLeftText.Text = "Все данные каталога удалены";
            Dialogs.Info(this, "Готово", "Каталог очищен.");
        }
        catch (Exception ex)
        {
            StatusLeftText.Text = "Ошибка удаления";
            Dialogs.Error(this, "Ошибка удаления данных", ex.Message);
        }
    }

    private async Task UpdateStatsAsync()
    {
        try
        {
            var stats = await Task.Run(_db.GetStats);
            var fileSize = DatabaseSizeOnDisk();

            StatusRightText.Text =
                $"Дисков в каталоге: {Format.Number(stats.VolumeCount)} · " +
                $"папок: {Format.Number(stats.FolderCount)} · " +
                $"объём данных: {Format.Bytes(stats.TotalBytes)}";

            DbStatsServiceText.Text =
                $"Дисков: {Format.Number(stats.VolumeCount)} · папок: {Format.Number(stats.FolderCount)} · " +
                $"файлов: {Format.Number(stats.FileCount)} · суммарный объём: {Format.Bytes(stats.TotalBytes)}";
            DbFileSizeText.Text = Format.Bytes(fileSize);
        }
        catch
        {
            // статистика не критична
        }
    }

    private void OpenDbFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = Path.GetDirectoryName(_db.Path);
            var arguments = File.Exists(_db.Path)
                ? $"/select,\"{_db.Path}\""
                : $"\"{directory}\"";
            Process.Start(new ProcessStartInfo("explorer.exe", arguments) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Dialogs.Error(this, "Не удалось открыть папку", ex.Message);
        }
    }

    // ------------------------------------------------------------- вспомогательное

    private long DatabaseSizeOnDisk()
    {
        long total = 0;
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try
            {
                var info = new FileInfo(_db.Path + suffix);
                if (info.Exists) total += info.Length;
            }
            catch { }
        }
        return total;
    }

    private string PathPrefix(string serial, string label)
    {
        if (_mountedBySerial.TryGetValue(serial, out var drive))
        {
            return drive.Mount + "\\";
        }

        return string.IsNullOrWhiteSpace(label) ? $"[{serial}]\\" : $"«{label}»\\";
    }

    internal static string Plural(int count, string one, string few, string many)
    {
        var mod100 = Math.Abs(count) % 100;
        if (mod100 is >= 11 and <= 14) return many;
        return (Math.Abs(count) % 10) switch
        {
            1 => one,
            2 or 3 or 4 => few,
            _ => many
        };
    }

    private async void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (CollectTab.IsRunning)
        {
            e.Cancel = true;
            var confirmedStop = CollectTab.IsChecking
                ? Dialogs.Confirm(this, "Идёт проверка диска",
                    "Остановить проверку и закрыть программу?\n\n" +
                    "Уже прочитанные файлы запомнятся, и в следующий раз проверка пройдёт быстрее.",
                    "Остановить и выйти", danger: true)
                : Dialogs.Confirm(this, "Идёт сбор архива",
                    "Остановить копирование и закрыть программу?\n\n" +
                    "Собранное сохранится. В следующий раз копирование продолжится с того же места.",
                    "Остановить и выйти", danger: true);
            if (!confirmedStop)
            {
                return;
            }

            await CollectTab.StopAsync();
            Close();
            return;
        }

        if (_busyTransfer)
        {
            Dialogs.Info(this, "Идёт операция с базой",
                "Дождитесь окончания сохранения копии или импорта и не закрывайте программу: база должна корректно завершить операцию.");
            e.Cancel = true;
            return;
        }

        if (!_scanning) return;

        var confirmed = Dialogs.Confirm(this, "Идёт сканирование",
            "Остановить сканирование и закрыть программу?\n\n" +
            "Незавершённый слепок не будет сохранён. Если у диска уже был слепок, он останется без изменений.",
            "Остановить и выйти", danger: true);

        if (!confirmed)
        {
            e.Cancel = true;
            return;
        }

        try { _scanCts?.Cancel(); } catch { }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        TryEnableDarkTitleBar();
    }

    private void TryEnableDarkTitleBar()
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            var enabled = 1;
            if (DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(handle, 19, ref enabled, sizeof(int));
            }
        }
        catch
        {
            // тёмный заголовок недоступен в этой версии Windows — не критично
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
