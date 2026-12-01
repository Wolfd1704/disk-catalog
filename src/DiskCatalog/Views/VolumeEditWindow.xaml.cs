using System.Windows;
using System.Windows.Input;
using DiskCatalog.Models;

namespace DiskCatalog.Views;

public partial class VolumeEditWindow : Window
{
    public VolumeEditWindow(VolumeRow volume)
    {
        InitializeComponent();

        DiskInfoText.Text = $"{volume.Serial} · {volume.Fs} · {volume.SizeText}";
        DiskNoBox.Text = volume.DiskNo is > 0 ? volume.DiskNo.Value.ToString() : "";
        DescriptionBox.Text = volume.Description;
        CommentBox.Text = volume.Comment;
        UpdateCounters();

        Loaded += (_, _) =>
        {
            DescriptionBox.Focus();
            DescriptionBox.CaretIndex = DescriptionBox.Text.Length;
        };
    }

    public int? DiskNo { get; private set; }
    public string Description { get; private set; } = "";
    public string Comment { get; private set; } = "";

    /// <summary>Проверка номера перед закрытием окна. Возвращает текст ошибки или null.</summary>
    public Func<int?, string?>? ValidateNumber { get; set; }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var numberText = DiskNoBox.Text.Trim();
        if (numberText.Length == 0)
        {
            DiskNo = null;
        }
        else if (!int.TryParse(numberText, out var number) || number <= 0)
        {
            ShowError("Номер диска должен быть целым положительным числом.");
            DiskNoBox.Focus();
            DiskNoBox.SelectAll();
            return;
        }
        else
        {
            DiskNo = number;
        }

        var validationError = ValidateNumber?.Invoke(DiskNo);
        if (validationError is not null)
        {
            ShowError(validationError);
            DiskNoBox.Focus();
            DiskNoBox.SelectAll();
            return;
        }

        Description = DescriptionBox.Text.Trim();
        Comment = CommentBox.Text.Trim();
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void DescriptionBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        UpdateCounters();

    private void CommentBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        UpdateCounters();

    private void UpdateCounters()
    {
        if (DescriptionCounter is null || CommentCounter is null) return;
        DescriptionCounter.Text = $"{DescriptionBox.Text.Length} / 50";
        CommentCounter.Text = $"{CommentBox.Text.Length} / 200";
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        DialogResult = false;
        Close();
    }

    private void HeaderBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }
}
