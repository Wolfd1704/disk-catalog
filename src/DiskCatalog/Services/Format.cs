using System.Globalization;

namespace DiskCatalog.Services;

public static class Format
{
    private static readonly string[] ByteUnits = { "Б", "КБ", "МБ", "ГБ", "ТБ", "ПБ" };

    public static string Bytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < ByteUnits.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{bytes.ToString("N0", CultureInfo.CurrentCulture)} Б"
            : $"{value.ToString("0.##", CultureInfo.CurrentCulture)} {ByteUnits[unit]}";
    }

    public static string Number(long value) => value.ToString("N0", CultureInfo.CurrentCulture);

    public static string Date(long unixMs)
    {
        if (unixMs <= 0) return "—";
        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToLocalTime()
                .ToString("dd.MM.yyyy HH:mm", CultureInfo.CurrentCulture);
        }
        catch
        {
            return "—";
        }
    }

    /// <summary>Только дата, без времени.</summary>
    public static string Day(long unixMs) => Date(unixMs).Split(' ')[0];

    public static string Duration(TimeSpan value)
    {
        var totalHours = (long)value.TotalHours;
        return totalHours > 0
            ? $"{totalHours} ч {value.Minutes:00} мин"
            : value.TotalMinutes >= 1
                ? $"{(int)value.TotalMinutes} мин {value.Seconds:00} с"
                : $"{value.Seconds} с";
    }
}
