using System.Windows;
using System.Windows.Input;

namespace DiskCatalog.Views;

public partial class MessageWindow : Window
{
    public MessageWindow(string title, string message, bool confirm, string okText,
        string cancelText, bool danger)
    {
        InitializeComponent();
        TitleText.Text = title;
        MessageText.Text = message;
        OkButton.Content = okText;

        if (confirm)
        {
            CancelButton.Content = cancelText;
            CancelButton.Visibility = Visibility.Visible;
        }
        else
        {
            CancelButton.Visibility = Visibility.Collapsed;
        }

        if (danger)
        {
            OkButton.Style = (Style)FindResource("DangerButton");
        }

        Loaded += (_, _) => OkButton.Focus();
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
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
