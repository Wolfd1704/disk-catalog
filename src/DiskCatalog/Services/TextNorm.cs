namespace DiskCatalog.Services;

/// <summary>
/// Приводит названия папок к виду, пригодному для регистронезависимого поиска
/// (SQLite сам по себе корректно понижает регистр только у латиницы).
/// </summary>
public static class TextNorm
{
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Trim().ToLowerInvariant().Replace('ё', 'е');
    }
}
