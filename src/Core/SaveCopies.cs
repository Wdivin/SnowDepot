using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace SnowDepot;

/// <summary>Почему сделана копия. Записывается в имя файла.</summary>
public enum CopyReason { Game, Played, Restore, Replaced, Edit, Sync, Profile }

/// <summary>
/// Архивы сейвов на этом компьютере. Не зависят от Git: пригодятся, если снимок ушёл из истории при сжатии
/// или локальные сейвы заменил вариант с сервера.
/// </summary>
sealed partial class SaveCopies(string folder, LogWriter log)
{
    const string TimeFormat = "yyyy-MM-dd_HH-mm-ss";
    const string Unfinished = ".zip.tmp";

    public sealed record Copy(string File, DateTime Made, CopyReason Reason, string Fingerprint);

    /// <summary>Копии от новых к старым. Посторонние файлы в папке не считаются копиями.</summary>
    public IReadOnlyList<Copy> List()
    {
        if (!Directory.Exists(folder)) return [];
        var found = new List<Copy>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.zip"))
        {
            var match = FileName().Match(Path.GetFileName(file));
            if (match.Success && Enum.TryParse<CopyReason>(match.Groups[2].Value, ignoreCase: true, out var reason) &&
                DateTime.TryParseExact(match.Groups[1].Value, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var made))
                found.Add(new Copy(file, made, reason, match.Groups[3].Value));
        }
        return [.. found.OrderByDescending(x => x.Made).ThenByDescending(x => x.File, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Делает копию и сверяет её. Неудача не мешает игре: копия дополнительная, основные сейвы хранит Git.
    /// </summary>
    /// <returns>true, если копия этих сейвов есть.</returns>
    public bool Make(string source, CopyReason reason)
    {
        try
        {
            if (!FileTree.HasSaves(source)) return false;
            var fingerprint = FileTree.Fingerprint(source);
            if (List().FirstOrDefault()?.Fingerprint == fingerprint)
            {
                log.Info("Копия этих сейвов уже есть.");
                return true;
            }
            var size = FileTree.Size(source);
            Directory.CreateDirectory(folder);
            // Рабочая копия для игры важнее, поэтому место для неё не занимается.
            if (FileTree.FreeBytes(folder) < size * 3 + (128L << 20))
            {
                log.Warn("Копия сейвов не сделана: мало свободного места.");
                return false;
            }
            foreach (var old in Directory.EnumerateFiles(folder, "*" + Unfinished)) File.Delete(old);

            var name = $"{DateTime.Now.ToString(TimeFormat, CultureInfo.InvariantCulture)}_{reason.ToString().ToLowerInvariant()}_{fingerprint}";
            var target = Path.Combine(folder, name + ".zip");
            var temporary = Path.Combine(folder, name + Unfinished);
            try
            {
                ZipFile.CreateFromDirectory(source, temporary, CompressionLevel.Fastest, includeBaseDirectory: false);
                if (Fingerprint(temporary) != fingerprint) throw new IOException("архив не совпал с исходными файлами");
                File.Move(temporary, target);
            }
            finally { File.Delete(temporary); }
            log.Ok($"Копия сейвов сделана: {Path.GetFileName(target)}, {FileTree.FormatBytes(new FileInfo(target).Length)}.");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            log.Warn($"Копия сейвов не сделана: {ex.Message}");
            return false;
        }
    }

    /// <summary>Переносит копии в другую папку. Что не удалось перенести, остаётся на месте.</summary>
    public void MoveTo(string target)
    {
        foreach (var copy in List())
        {
            try
            {
                Directory.CreateDirectory(target);
                File.Move(copy.File, Path.Combine(target, Path.GetFileName(copy.File)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Warn($"Копия {Path.GetFileName(copy.File)} осталась в прежней папке: {ex.Message}");
            }
        }
    }

    /// <summary>Удаляет лишние и старые копии. Самая новая остаётся всегда.</summary>
    public void Trim(int count, int days)
    {
        foreach (var copy in List().Skip(1).Where((x, i) => i + 1 >= count || x.Made < DateTime.Now.AddDays(-days)))
        {
            try
            {
                File.Delete(copy.File);
                log.Info($"Старая копия удалена: {Path.GetFileName(copy.File)}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Warn($"Старая копия не удалена: {ex.Message}");
            }
        }
    }

    public Copy Find(string file) => List().FirstOrDefault(x => x.File.Equals(file, StringComparison.OrdinalIgnoreCase))
        ?? throw new LauncherException("Этой копии уже нет.");

    /// <summary>Распаковывает копию и убеждается, что она цела.</summary>
    public void Extract(Copy copy, string destination)
    {
        try { ZipFile.ExtractToDirectory(copy.File, destination); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new LauncherException($"Не удалось прочитать копию: {ex.Message}", ex);
        }
        if (FileTree.Fingerprint(destination) != copy.Fingerprint) throw new LauncherException("Копия повреждена, вернуться к ней нельзя.");
    }

    public static SaveSummary? ReadSummary(string file)
    {
        try
        {
            using var archive = ZipFile.OpenRead(file);
            SaveSummary? summary = null;
            foreach (var entry in archive.Entries.Where(x => x.FullName == x.Name && SaveSummary.IsSaveSlot(x.Name)))
            {
                using var reader = new StreamReader(entry.Open());
                summary = SaveSummary.Newest(summary, SaveSummary.TryParse(reader.ReadToEnd()));
            }
            return summary;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    static string Fingerprint(string file)
    {
        using var archive = ZipFile.OpenRead(file);
        return FileTree.Fingerprint(archive.Entries.Where(x => x.Name.Length > 0)
            .Select(x => (x.FullName.Replace('/', '\\'), (Func<Stream>)x.Open)));
    }

    [GeneratedRegex(@"^(\d{4}-\d\d-\d\d_\d\d-\d\d-\d\d)_([a-z]+)_([0-9a-f]{12})\.zip$")]
    private static partial Regex FileName();
}
