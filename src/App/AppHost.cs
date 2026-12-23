using System.Diagnostics;
using System.IO;
using System.Windows;

namespace SnowDepot.App;

/// <summary>Общее состояние окна: настройки, текущая операция и обновления.</summary>
sealed class AppHost
{
    public AppHost(AppPaths paths, UpdateController updates)
    {
        Paths = paths;
        Updates = updates;
        Script = new ScriptImport(paths);
        Ui = new WindowUi(System.Windows.Threading.Dispatcher.CurrentDispatcher, () => Window);
    }

    public AppPaths Paths { get; }
    public UpdateController Updates { get; }
    public ScriptImport Script { get; }
    public WindowUi Ui { get; }
    public Window? Window { get; set; }

    public bool Busy { get; private set; }
    public event Action? BusyChanged;
    public event Action? SettingsChanged;
    public event Action<string>? Navigate;

    /// <summary>Настройки из файла; если их нет или они повреждены — значения по умолчанию.</summary>
    public Settings LoadSettings()
    {
        try { return Settings.Load(Paths.SettingsFile); }
        catch (LauncherException) { return new Settings(); }
    }

    public void SaveSettings(Settings settings)
    {
        // Непрочитанный файл мог быть создан новой версией, поэтому он остаётся рядом.
        if (File.Exists(Paths.SettingsFile))
        {
            try { Settings.Load(Paths.SettingsFile); }
            catch (LauncherException) { File.Copy(Paths.SettingsFile, Paths.SettingsFile + ".bad", true); }
        }
        settings.Save(Paths.SettingsFile);
        ApplyTheme(settings.App.Theme);
        SettingsChanged?.Invoke();
    }

    public static void ApplyTheme(AppTheme theme)
    {
        if (Application.Current is { } app)
            app.ThemeMode = theme switch
            {
                AppTheme.Light => ThemeMode.Light,
                AppTheme.Dark => ThemeMode.Dark,
                _ => ThemeMode.System,
            };
    }

    /// <summary>В тестах окно не должно перехватывать фокус.</summary>
    internal bool Quiet { get; set; }

    public void HideForGame()
    {
        if (!Quiet && Window is { } window) window.WindowState = WindowState.Minimized;
    }

    public void ShowAfterGame()
    {
        if (Quiet || Window is not { WindowState: WindowState.Minimized } window) return;
        window.WindowState = WindowState.Normal;
        window.Activate();
    }

    /// <summary>Запуск без ожидания. Непредвиденная ошибка попадёт в общий обработчик, а не потеряется.</summary>
    public static async void Start(Task task) => await task;

    public void Go(string page) => Navigate?.Invoke(page);

    /// <summary>Выполняет операцию в фоне. Одновременно может идти только одна.</summary>
    public async Task<T> Run<T>(Func<T> action)
    {
        if (Busy) throw new LauncherException("Дождись завершения текущей операции.");
        Busy = true;
        Updates.Cancel();
        BusyChanged?.Invoke();
        try { return await Task.Run(action); }
        finally
        {
            Busy = false;
            BusyChanged?.Invoke();
        }
    }

    /// <summary>Переносит настройки и репозиторий скрипта. Папка скрипта не меняется.</summary>
    public async Task ImportFromScript()
    {
        Settings imported;
        LauncherConfig config;
        bool copy;
        try
        {
            imported = await Task.Run(Script.ReadSettings);
            imported.App = LoadSettings().App;
            config = LauncherConfig.Resolve(imported, Paths);
            copy = Script.HasRepository && !HasRepository(config.Repository);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            AppDialog.Tell(Window, "Не удалось прочитать настройки скрипта", ex.Message);
            return;
        }

        var text = $"Игра: {config.GameExe}\nВетка: {config.Remote}/{config.Branch}\n\n" + (copy
            ? $"Личный репозиторий будет скопирован в {config.Repository}. "
            : "Личный репозиторий уже есть, он останется как есть. ") +
            "Папка скрипта не изменится, им можно будет пользоваться и дальше.";
        if (AppDialog.Ask(Window, "Перенести из Snowrunner-Starter?", text, null, "Перенести", "Отмена") != 0) return;
        try
        {
            if (copy) await Run(() => { new RepositorySetup(Paths, Ui).CopyFrom(Script.Repository, config); return true; });
            SaveSettings(imported);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            AppDialog.Tell(Window, "Перенос не выполнен", ex.Message + "\n\nНастройки не изменены.");
        }
    }

    public static bool HasRepository(string folder) => Directory.Exists(Path.Combine(folder, ".git"));

    public static bool IsExpected(Exception ex) =>
        ex is LauncherException or GitException or IOException or UnauthorizedAccessException;

    /// <summary>Открывает папку, а если её ещё нет — ближайшую существующую.</summary>
    public void OpenFolder(string path)
    {
        var folder = path;
        while (!Directory.Exists(folder))
        {
            if (Path.GetDirectoryName(folder) is not { Length: > 0 } parent)
            {
                AppDialog.Tell(Window, "Папка недоступна", path);
                return;
            }
            folder = parent;
        }
        Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true, Verb = "open" })?.Dispose();
    }

    public void OpenFile(string path)
    {
        if (!File.Exists(path))
        {
            AppDialog.Tell(Window, "Файла ещё нет", path);
            return;
        }
        Process.Start(new ProcessStartInfo("notepad.exe") { UseShellExecute = true, ArgumentList = { path } })?.Dispose();
    }
}
