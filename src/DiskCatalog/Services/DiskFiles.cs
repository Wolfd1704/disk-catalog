using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace DiskCatalog.Services;

/// <summary>SHA-256 файла. Два файла с одинаковой суммой — это один и тот же файл.</summary>
public readonly record struct FileHash(UInt128 High, UInt128 Low)
{
    private const int HalfLength = 32;

    public static FileHash From(ReadOnlySpan<byte> bytes) =>
        new(System.Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(bytes),
            System.Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(bytes[16..]));

    public static bool TryParse(string text, out FileHash hash)
    {
        hash = default;
        if (text.Length != HalfLength * 2 ||
            !UInt128.TryParse(text.AsSpan(0, HalfLength), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var high) ||
            !UInt128.TryParse(text.AsSpan(HalfLength), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var low))
        {
            return false;
        }
        hash = new FileHash(high, low);
        return true;
    }

    public override string ToString() => High.ToString("x32", CultureInfo.InvariantCulture) + Low.ToString("x32", CultureInfo.InvariantCulture);
}

/// <summary>Общее для копирования и проверки: длинные пути, служебные папки, сообщения об ошибках.</summary>
internal static class DiskFiles
{
    public static readonly HashSet<string> ExcludedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "$RECYCLE.BIN",
        "System Volume Information",
        "RECYCLER"
    };

    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;

    /// <summary>Не даёт компьютеру уснуть, пока идёт работа: она занимает часы.</summary>
    public static T KeepAwake<T>(Func<T> work)
    {
        SetThreadExecutionState(EsContinuous | EsSystemRequired);
        try
        {
            return work();
        }
        finally
        {
            SetThreadExecutionState(EsContinuous);
        }
    }

    /// <summary>С приставкой \\?\ читаются длинные пути и папки с пробелом или точкой в конце имени.</summary>
    public static string LongPath(string root, string relative)
    {
        var path = relative.Length == 0 ? root.TrimEnd('\\') + "\\" : root.TrimEnd('\\') + "\\" + relative;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

    public static string Join(string folder, string name) => folder.Length == 0 ? name : folder + "\\" + name;

    /// <summary>Сообщение Windows на языке системы: у .NET оно английское и с длинным путём.</summary>
    public static string Describe(Exception ex) =>
        (ex.HResult & 0xFFFF0000) == 0x80070000 ? new Win32Exception(ex.HResult & 0xFFFF).Message : ex.Message;

    public static bool IsHidden(FileSystemInfo entry) =>
        (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}

/// <summary>Диск отключился или место кончилось: продолжать нельзя.</summary>
internal sealed class StoppedException(string message) : Exception(message);

/// <summary>Считает SHA-256 файла большими кусками; прочитанное сообщает для строки хода.</summary>
internal sealed class FileHasher
{
    private const int BufferSize = 4 * 1024 * 1024;
    private const int Alignment = 4096;

    /// <summary>FILE_FLAG_NO_BUFFERING: проверка должна читать сам диск, а не копию файла в памяти.</summary>
    private const FileOptions NoBuffering = (FileOptions)0x20000000;

    private readonly Action<long> _advance;
    private readonly CancellationToken _cancellationToken;

    public FileHasher(Action<long> advance, CancellationToken cancellationToken)
    {
        _advance = advance;
        _cancellationToken = cancellationToken;

        // Чтение мимо кэша требует буфера, выровненного по сектору.
        var bytes = GC.AllocateUninitializedArray<byte>(BufferSize + Alignment, pinned: true);
        var shift = (int)(Alignment - Marshal.UnsafeAddrOfPinnedArrayElement(bytes, 0) % Alignment) % Alignment;
        Buffer = bytes.AsMemory(shift, BufferSize);
    }

    public Memory<byte> Buffer { get; }

    public FileHash Hash(string path, bool fromDisk)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var input = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            fromDisk ? NoBuffering : FileOptions.SequentialScan);
        long offset = 0;
        while (true)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var read = RandomAccess.Read(input, Buffer.Span, offset);
            hash.AppendData(Buffer.Span[..read]);
            offset += read;
            _advance(read);
            // Мимо кэша читаются целые секторы: неполный буфер означает конец файла.
            if (read < Buffer.Length && (fromDisk || read == 0)) break;
        }
        return FileHash.From(hash.GetHashAndReset());
    }
}
