using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using DiskCatalog.Models;

namespace DiskCatalog.Services;

/// <summary>
/// Перечисляет локальные и съёмные носители и определяет их по серийному номеру тома,
/// а не по букве диска.
/// </summary>
public static class DriveService
{
    public static List<DriveRow> GetDrives()
    {
        var result = new List<DriveRow>();

        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch
        {
            return result;
        }

        foreach (var drive in drives)
        {
            try
            {
                if (!drive.IsReady) continue;
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;

                var root = drive.RootDirectory.FullName;
                var serial = "";
                var fs = "";
                var label = "";

                try
                {
                    var labelBuffer = new StringBuilder(261);
                    var fsBuffer = new StringBuilder(261);
                    if (GetVolumeInformation(
                            root,
                            labelBuffer, labelBuffer.Capacity,
                            out var serialNumber,
                            out _,
                            out _,
                            fsBuffer, fsBuffer.Capacity))
                    {
                        serial = serialNumber.ToString("X8");
                        label = labelBuffer.ToString();
                        fs = fsBuffer.ToString();
                    }
                }
                catch
                {
                    // метку/серийный номер прочитать не удалось — диск всё равно покажем
                }

                if (string.IsNullOrEmpty(fs))
                {
                    try { fs = drive.DriveFormat; } catch { }
                }

                if (string.IsNullOrEmpty(label))
                {
                    try { label = drive.VolumeLabel; } catch { }
                }

                long totalSize = 0;
                long freeSpace = 0;
                try { totalSize = drive.TotalSize; } catch { }
                try { freeSpace = drive.AvailableFreeSpace; } catch { }

                result.Add(new DriveRow
                {
                    RootPath = root,
                    Label = label,
                    Serial = serial,
                    Fs = fs,
                    TotalSize = totalSize,
                    FreeSpace = freeSpace
                });
            }
            catch
            {
                // нечитаемый/отключившийся диск пропускаем
            }
        }

        return result.OrderBy(d => d.RootPath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformation(
        string lpRootPathName,
        StringBuilder? lpVolumeNameBuffer,
        int nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        StringBuilder? lpFileSystemNameBuffer,
        int nFileSystemNameSize);
}
