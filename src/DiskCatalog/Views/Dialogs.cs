using System.Windows;

namespace DiskCatalog.Views;

public static class Dialogs
{
    public static void Info(Window? owner, string title, string message)
    {
        Show(owner, new MessageWindow(title, message, false, "Понятно", "Отмена", false));
    }

    public static void Error(Window? owner, string title, string message)
    {
        Show(owner, new MessageWindow(title, message, false, "Закрыть", "Отмена", false));
    }

    public static bool Confirm(Window? owner, string title, string message,
        string okText = "Продолжить", bool danger = false, string cancelText = "Отмена")
    {
        return Show(owner, new MessageWindow(title, message, true, okText, cancelText, danger));
    }

    private static bool Show(Window? owner, MessageWindow window)
    {
        if (owner is { IsLoaded: true })
        {
            window.Owner = owner;
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        return window.ShowDialog() == true;
    }
}
