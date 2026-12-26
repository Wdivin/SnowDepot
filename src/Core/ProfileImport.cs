using System.IO.Compression;

namespace SnowDepot;

/// <summary>С чего начинается новый профиль.</summary>
public abstract record ProfileSource
{
    /// <summary>Игра с самого начала.</summary>
    /// <param name="KeepSettings">Взять язык, графику и мышь из выбранного профиля.</param>
    public sealed record NewGame(bool KeepSettings) : ProfileSource;

    /// <summary>Сейвы выбранного профиля. null — последние.</summary>
    public sealed record Saves(HistoryItem? Item = null) : ProfileSource;

    /// <summary>Папка с сейвами или архив zip с ними.</summary>
    public sealed record Folder(string Path) : ProfileSource;
}

/// <summary>Сейвы, которые игрок принёс сам: папка или архив.</summary>
static class ProfileImport
{
    /// <summary>Настоящие сейвы занимают около ста мегабайт. Больше — почти наверняка не та папка.</summary>
    const long Limit = 1L << 30;

    public static void Read(string path, string saves, LogWriter log)
    {
        try
        {
            if (File.Exists(path) && path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) Unpack(path, saves);
            else if (Directory.Exists(path))
            {
                var source = HasSlots(path) || !HasSlots(Path.Combine(path, "remote")) ? path : Path.Combine(path, "remote");
                if (!HasSlots(source)) throw NoSaves();
                if (FileTree.Size(source) > Limit) throw TooBig();
                new FileTree(log).Mirror(source, saves);
            }
            else throw new LauncherException("Папка или архив не найдены.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new LauncherException($"Не удалось прочитать сейвы: {ex.Message}", ex);
        }
    }

    static void Unpack(string file, string saves)
    {
        using var archive = ZipFile.OpenRead(file);
        // Сейвы могли упаковать вместе с папкой, в которой они лежали.
        var slot = archive.Entries.Where(x => SaveSummary.IsSaveSlot(x.Name)).OrderBy(x => x.FullName.Length).FirstOrDefault() ?? throw NoSaves();
        var root = slot.FullName[..^slot.Name.Length];
        var entries = archive.Entries.Where(x => x.Name.Length > 0 && x.FullName.StartsWith(root, StringComparison.Ordinal)).ToArray();
        if (entries.Sum(x => x.Length) > Limit) throw TooBig();
        foreach (var entry in entries)
        {
            var target = Path.GetFullPath(Path.Combine(saves, entry.FullName[root.Length..]));
            if (!PathGuard.Contains(saves, target)) throw new LauncherException("В архиве есть недопустимые пути.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target);
        }
    }

    static bool HasSlots(string folder) => Directory.Exists(folder) &&
        Directory.EnumerateFiles(folder, "*.cfg").Any(x => SaveSummary.IsSaveSlot(Path.GetFileName(x)));

    static LauncherException NoSaves() => new("Здесь нет сейвов SnowRunner. Нужна папка или архив, где лежит CompleteSave.cfg.");
    static LauncherException TooBig() => new("Здесь слишком много данных для сейвов SnowRunner. Выбери саму папку с сейвами.");
}
