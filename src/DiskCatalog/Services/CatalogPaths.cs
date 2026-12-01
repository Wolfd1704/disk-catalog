using System.IO;
using System.Windows;

namespace DiskCatalog.Services;

public static class CatalogPaths
{
    /// <summary>
    /// По умолчанию база лежит в %LOCALAPPDATA%\DiskCatalog\catalog.db.
    /// --db "путь" задаёт другое место, portable.txt рядом с exe включает портативный режим.
    /// </summary>
    public static string Resolve(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--db", StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetFullPath(args[i + 1]);
            }
        }

        var exeDirectory = AppContext.BaseDirectory;
        if (File.Exists(Path.Combine(exeDirectory, "portable.txt")))
        {
            return Path.Combine(exeDirectory, "catalog.db");
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "DiskCatalog", "catalog.db");
    }
}
