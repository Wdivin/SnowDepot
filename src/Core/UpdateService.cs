using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SnowDepot;

public sealed record AvailableUpdate(Version Version, ReleaseManifest Manifest)
{
    public string Display => UpdateService.Display(Version);
}

/// <summary>Поиск, загрузка и установка подписанных выпусков с GitHub. Механизм взят из 1C-Starter.</summary>
public sealed partial class UpdateService(AppPaths paths, string installedExe, Version current,
    UpdateTransfer transfer, string publicKey = ReleaseManifest.PublicKey)
{
    public const string ExeName = "SnowDepot.exe";
    const string StageName = ".update";
    const string ManifestName = "release.json";
    const string Releases = "https://github.com/Wdivin/SnowDepot/releases/";
    const string Index = "https://api.github.com/repos/Wdivin/SnowDepot/releases?per_page=100";
    const int ManifestLimit = 16384;
    const long ExeLimit = 250_000_000;

    readonly string installFolder = Path.GetDirectoryName(installedExe)!;
    AvailableUpdate? staged;

    string StageFolder => Path.Combine(installFolder, StageName);
    string StagedExe => Path.Combine(StageFolder, ExeName);

    /// <summary>Скачанное и проверенное обновление, готовое к установке.</summary>
    public AvailableUpdate? Ready => staged;

    /// <summary>Страница выпуска с описанием изменений.</summary>
    public static string PageOf(string version) => $"{Releases}tag/v{version}";

    public static string Display(Version v) => v.ToString(3) + (v.Revision > 0 ? $"-rc.{v.Revision}" : "");

    /// <summary>Четвёртое число — номер тестовой сборки. Ноль означает готовый выпуск, он новее всех своих тестовых.</summary>
    internal static bool Newer(Version next, Version current)
    {
        if (next.ToString(3) != current.ToString(3)) return next > current;
        return current.Revision > 0 && (next.Revision == 0 || next.Revision > current.Revision);
    }

    /// <summary>Ищет выпуск новее установленного. Файл программы не скачивает.</summary>
    public async Task<AvailableUpdate?> Find(UpdateChannel channel, CancellationToken token)
    {
        if (channel == UpdateChannel.Off) return null;
        AvailableUpdate? found = null;
        try
        {
            found = Parse(await ReadText(Releases + "latest/download/" + ManifestName, ManifestLimit, token).ConfigureAwait(false));
            if (found.Version.Revision != 0) throw new InvalidDataException("Ожидался стабильный выпуск.");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        { /* Стабильных выпусков ещё не было. */ }

        if (channel == UpdateChannel.Preview)
        {
            var index = await ReadText(Index, 4_000_000, token).ConfigureAwait(false);
            if (FindPreview(index, found?.Version ?? new Version(0, 0, 0, 0)) is { } preview)
            {
                found = Parse(await ReadText($"{Releases}download/v{Display(preview)}/{ManifestName}", ManifestLimit, token).ConfigureAwait(false));
                if (found.Version != preview) throw new InvalidDataException("Подписанная версия не совпадает с тестовым выпуском.");
            }
        }
        return found is not null && Newer(found.Version, current) ? found : null;
    }

    AvailableUpdate Parse(string json)
    {
        var manifest = ReleaseManifest.Verify(json, publicKey);
        return new AvailableUpdate(Version.Parse(manifest.Version), manifest);
    }

    async Task<string> ReadText(string url, int limit, CancellationToken token)
    {
        using var data = new MemoryStream();
        await transfer.Download(url, data, limit, token).ConfigureAwait(false);
        return Encoding.UTF8.GetString(data.ToArray());
    }

    internal static Version? FindPreview(string index, Version stable)
    {
        using var document = JsonDocument.Parse(index);
        Version? selected = null;
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("prerelease", out var preview) || preview.ValueKind != JsonValueKind.True ||
                !item.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
                !item.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String) continue;
            var match = PreviewTag().Match(tag.GetString()!);
            if (!match.Success || !Version.TryParse($"{match.Groups[1].Value}.{match.Groups[2].Value}", out var version) ||
                version.Revision > 65534 || "v" + Display(version) != tag.GetString() || !Newer(version, selected ?? stable)) continue;
            selected = version;
        }
        return selected;
    }

    public async Task Download(AvailableUpdate update, IProgress<DownloadProgress>? progress, CancellationToken token)
    {
        if (staged == update && File.Exists(StagedExe)) return;
        staged = null;
        Directory.CreateDirectory(StageFolder);
        if (IsStaged(update))
        {
            staged = update;
            return;
        }
        var temporary = Path.Combine(StageFolder, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                await transfer.Download($"{Releases}download/v{update.Display}/{ExeName}", file, ExeLimit, token, progress, resume: true).ConfigureAwait(false);
            Validate(temporary, update.Manifest);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, StagedExe, true);
            AtomicFile.Write(Path.Combine(StageFolder, ManifestName), update.Manifest.ToJson());
            staged = update;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    /// <summary>Файл мог остаться с прошлого запуска, повторно его скачивать незачем.</summary>
    bool IsStaged(AvailableUpdate update)
    {
        if (!File.Exists(StagedExe)) return false;
        try
        {
            Validate(StagedExe, update.Manifest);
            AtomicFile.Write(Path.Combine(StageFolder, ManifestName), update.Manifest.ToJson());
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Убирает папку уже установленного обновления. Неудача не важна: повторится при следующем запуске.</summary>
    public void CleanUp()
    {
        try
        {
            if (!Directory.Exists(StageFolder)) return;
            foreach (var part in Directory.GetFiles(StageFolder, "*.tmp")) File.Delete(part);
            if (File.Exists(StagedExe) &&
                Version.TryParse(FileVersionInfo.GetVersionInfo(StagedExe).FileVersion, out var version) && Newer(version, current)) return;
            Directory.Delete(StageFolder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Установщик ещё завершается. */ }
    }

    static void Validate(string file, ReleaseManifest manifest)
    {
        using var stream = File.OpenRead(file);
        if (Convert.ToHexString(SHA256.HashData(stream)) != manifest.Hash ||
            FileVersionInfo.GetVersionInfo(file).FileVersion != manifest.Version)
            throw new InvalidDataException("Файл обновления не соответствует подписанной версии.");
    }

    /// <summary>
    /// Запускает установщик, который дождётся выхода этого процесса. false — ставить нечего
    /// или есть незавершённая сессия: её лучше закончить той же версией.
    /// </summary>
    public bool StartInstaller(bool restart)
    {
        if (staged is null || File.Exists(paths.SessionRecordFile)) return false;
        using var stream = File.OpenRead(StagedExe);
        var manifest = ReleaseManifest.Verify(File.ReadAllText(Path.Combine(StageFolder, ManifestName)), publicKey);
        if (manifest.Version != staged.Manifest.Version) throw new InvalidDataException("Отложенный выпуск изменился. Проверь обновления ещё раз.");
        Validate(StagedExe, manifest);
        var start = new ProcessStartInfo(StagedExe)
        {
            UseShellExecute = false,
            ArgumentList = { "--install", Environment.ProcessId.ToString(), Path.GetFileName(installedExe) },
        };
        if (restart) start.ArgumentList.Add("--restart");
        Process.Start(start)?.Dispose();
        return true;
    }

    /// <summary>
    /// Выполняется новой версией из папки .update. Возвращает установленную программу.
    /// Во время игры или восстановления не устанавливает: блокировка сессии занята.
    /// </summary>
    public static string Install(AppPaths paths, string stagedExe, int parent, string targetName, string publicKey = ReleaseManifest.PublicKey)
    {
        var stage = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(stagedExe))!);
        if (stage.Name != StageName || stage.Parent is null) throw new InvalidOperationException("Неверная папка обновления.");
        // Скачанный файл могли переименовать, но он обязан лежать прямо над папкой .update.
        if (targetName != Path.GetFileName(targetName) || !targetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Неверное имя программы.");
        var target = Path.Combine(stage.Parent.FullName, targetName);
        try
        {
            using var process = Process.GetProcessById(parent);
            if (!process.WaitForExit(30000)) throw new TimeoutException("Прежняя версия не завершила работу, обновление отложено.");
        }
        catch (ArgumentException) { /* Уже завершён. */ }

        using var hold = SessionLock.Acquire(paths);
        var manifest = ReleaseManifest.Verify(File.ReadAllText(Path.Combine(stage.FullName, ManifestName)), publicKey);
        using var source = File.OpenRead(stagedExe);
        Validate(stagedExe, manifest);
        if (!File.Exists(target)) throw new FileNotFoundException("Не найдена установленная программа.", target);
        if (!Newer(Version.Parse(manifest.Version), Version.Parse(FileVersionInfo.GetVersionInfo(target).FileVersion!))) return target;
        var replacement = $"{target}.{Guid.NewGuid():N}.new";
        try
        {
            File.Copy(stagedExe, replacement);
            Validate(replacement, manifest);
            // Прежняя версия остаётся рядом на случай отката.
            File.Replace(replacement, target, target + ".previous");
        }
        finally
        {
            File.Delete(replacement);
        }
        return target;
    }

    [GeneratedRegex(@"^v(\d{1,5}\.\d{1,5}\.\d{1,5})-rc\.([1-9]\d{0,4})$")]
    private static partial Regex PreviewTag();
}
