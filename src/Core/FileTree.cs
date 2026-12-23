using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SnowDepot;

/// <summary>Копирование, сверка, перемещение и удаление папок с сохранениями.</summary>
sealed class FileTree(LogWriter log)
{
    const int MoveAttempts = 10;

    /// <summary>Делает destination точной копией source и сверяет содержимое.</summary>
    public void Mirror(string source, string destination)
    {
        if (!Directory.Exists(source)) throw new LauncherException($"Исходная папка не найдена: {source}");
        Directory.CreateDirectory(destination);
        log.Info($"Зеркалирование: {source} -> {destination}");
        var watch = Stopwatch.StartNew();
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var oem = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        var result = ProcessRunner.Run(RobocopyPath,
            [source, destination, "/MIR", "/COPY:DAT", "/DCOPY:DAT", "/R:2", "/W:1", "/XJ", "/NFL", "/NDL", "/NP"],
            encoding: oem);
        log.Info($"Robocopy завершён с кодом {result.ExitCode} за {watch.Elapsed.TotalSeconds:0.0} сек.");
        if (result.ExitCode is >= 8 or < 0)
        {
            log.Detail(result.Output.Trim());
            throw new LauncherException($"Ошибка robocopy {result.ExitCode}: {source} -> {destination}");
        }
        Verify(source, destination);
    }

    public static string RobocopyPath => Path.Combine(Environment.SystemDirectory, "robocopy.exe");

    public void Verify(string source, string destination)
    {
        log.Info("Проверяю состав, размеры и SHA-256 копии.");
        var watch = Stopwatch.StartNew();
        var a = List(source);
        var b = List(destination);
        if (a.Count != b.Count)
            throw new LauncherException($"Проверка копии не пройдена: в источнике {a.Count} файлов, в копии {b.Count}.");
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i].Relative != b[i].Relative || a[i].Length != b[i].Length)
                throw new LauncherException($"Проверка состава копии не пройдена около '{a[i].Relative}'.");
        }
        string? mismatch = null;
        try
        {
            Parallel.For(0, a.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, (i, state) =>
            {
                if (Hash(a[i].Full).AsSpan().SequenceEqual(Hash(b[i].Full))) return;
                mismatch = a[i].Relative;
                state.Stop();
            });
        }
        catch (AggregateException ex)
        {
            throw new LauncherException($"Не удалось сверить копию: {ex.InnerExceptions[0].Message}", ex);
        }
        if (mismatch is not null) throw new LauncherException($"SHA-256 не совпал для '{mismatch}'.");
        log.Ok($"Копия проверена: {a.Count} файлов, {FormatBytes(a.Sum(x => x.Length))}, {watch.Elapsed.TotalSeconds:0.0} сек.");
    }

    static byte[] Hash(string file)
    {
        using var stream = File.OpenRead(file);
        return SHA256.HashData(stream);
    }

    /// <summary>Короткий отпечаток содержимого папки: имена и SHA-256 всех файлов.</summary>
    public static string Fingerprint(string folder) =>
        Fingerprint(List(folder).Select(x => (x.Relative, (Func<Stream>)(() => File.OpenRead(x.Full)))));

    public static string Fingerprint(IEnumerable<(string Relative, Func<Stream> Open)> items)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (relative, open) in items.OrderBy(x => x.Relative, StringComparer.Ordinal))
        {
            using var stream = open();
            hash.AppendData(Encoding.UTF8.GetBytes(relative + "\0"));
            hash.AppendData(SHA256.HashData(stream));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..12];
    }

    sealed record Item(string Relative, string Full, long Length);

    static List<Item> List(string root)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return Files(new DirectoryInfo(root))
            .Select(x => new Item(Path.GetRelativePath(root, x.FullName), x.FullName, x.Length))
            .OrderBy(x => x.Relative, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Все файлы, включая скрытые. Ссылки на папки не раскрываются, как и в robocopy /XJ.</summary>
    static IEnumerable<FileInfo> Files(DirectoryInfo folder)
    {
        foreach (var entry in folder.EnumerateFileSystemInfos())
        {
            if (entry is FileInfo file) yield return file;
            else if (entry is DirectoryInfo child && child.LinkTarget is null)
                foreach (var nested in Files(child)) yield return nested;
        }
    }

    public static bool HasSaves(string folder) => Directory.Exists(folder) &&
        Files(new DirectoryInfo(folder)).Any(x => x.Extension.Equals(".cfg", StringComparison.OrdinalIgnoreCase));

    public static int CountSaves(string folder) =>
        Files(new DirectoryInfo(folder)).Count(x => x.Extension.Equals(".cfg", StringComparison.OrdinalIgnoreCase));

    public static long Size(string folder) => Directory.Exists(folder)
        ? Files(new DirectoryInfo(folder)).Sum(x => x.Length)
        : 0;

    public static long FreeBytes(string path) => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;

    /// <summary>
    /// Переименование в пределах диска. Сразу после игры файлы может держать антивирус,
    /// поэтому при занятости делается несколько попыток.
    /// </summary>
    public void Move(string source, string destination)
    {
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new LauncherException($"Путь уже занят: {destination}");
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= MoveAttempts || !Directory.Exists(source) || Directory.Exists(destination))
                    throw new LauncherException($"Не удалось переместить '{source}' в '{destination}': {ex.Message}", ex);
                if (attempt == 1) log.Warn($"Папка занята, жду освобождения: {source}");
                Thread.Sleep(500);
            }
        }
    }

    public static void Delete(string folder)
    {
        var root = new DirectoryInfo(folder);
        if (!root.Exists) return;
        foreach (var file in Files(root))
            if (file.IsReadOnly) file.IsReadOnly = false;
        root.Delete(recursive: true);
    }

    public static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.00} ГБ",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.00} МБ",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0.00} КБ",
        _ => $"{bytes} байт",
    };
}
