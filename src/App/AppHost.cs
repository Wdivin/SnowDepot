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
        Setup = new Installation(InstallLocations.Default(paths), Environment.ProcessPath!);
        Git = PortableGit.CreateDefault(paths);
        Ui = new WindowUi(System.Windows.Threading.Dispatcher.CurrentDispatcher, () => Window);
    }

    public AppPaths Paths { get; }
    public UpdateController Updates { get; }
    public ScriptImport Script { get; }
    public WindowUi Ui { get; }
    public Window? Window { get; set; }

    /// <summary>Установка на этот компьютер.</summary>
    public Installation Setup { get; init; }

    /// <summary>Загрузка Git для тех, у кого его нет.</summary>
    public PortableGit Git { get; init; }

    /// <summary>Скачивает Git. Ход показывает вызывающий.</summary>
    public Task<bool> DownloadGit(Action<string> show)
    {
        var progress = new Progress<DownloadProgress>(x => show($"Скачиваю Git: {x.Details}"));
        return Run(() =>
        {
            Git.Install(progress).GetAwaiter().GetResult();
            return true;
        });
    }

    /// <summary>Папка для копий на другом диске, если он есть: поломку этого диска она переживёт.</summary>
    internal Func<string, string?> OtherDisk { get; init; } = current =>
    {
        try
        {
            return DriveInfo.GetDrives()
                .Where(x => x is { DriveType: DriveType.Fixed, IsReady: true } && x.AvailableFreeSpace > 5L << 30 &&
                    !x.Name.Equals(Path.GetPathRoot(current), StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(x => x.AvailableFreeSpace).Select(x => Path.Combine(x.Name, "SnowDepot", "Backups")).FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    };

    /// <summary>Значок в области уведомлений. В тестах его нет.</summary>
    public ITray? Tray { get; set; }

    /// <summary>Вкладка настроек, открытая последней.</summary>
    public string? SettingsTab { get; set; }

    // Действия за пределами программы. Тесты подменяют их, чтобы не трогать буфер обмена и браузер.
    internal Action<string> OpenUrl { get; set; } = url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
    internal Action<string> CopyText { get; set; } = text => Clipboard.SetDataObject(text, copy: true);
    internal Action<string> StartInstalled { get; set; } = exe =>
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, ArgumentList = { "--wait", Environment.ProcessId.ToString() } })?.Dispose();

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

    bool gameStarted;
    bool returned;

    public void HideForGame()
    {
        (gameStarted, returned) = (true, false);
        if (Window is not { } window) return;
        switch (LoadSettings().App.DuringGame)
        {
            case GameWindow.Tray when Tray is not null: window.Hide(); break;
            case GameWindow.Keep: break;
            default: window.WindowState = WindowState.Minimized; break;
        }
    }

    public void ShowWindow()
    {
        if (Window is not { } window) return;
        if (!window.IsVisible) window.Show();
        // WindowState = Normal потерял бы разворот на весь экран, а Windows его помнит.
        if (window.WindowState == WindowState.Minimized) NativeWindow.Restore(window);
        NativeWindow.Lift(window);
        // Вопрос не должен остаться под главным окном.
        var dialog = Application.Current?.Windows.OfType<AppDialog>().LastOrDefault(x => x.IsVisible);
        if (dialog is not null) NativeWindow.Lift(dialog);
        if (!Quiet) (dialog ?? window).Activate();
    }

    /// <summary>Игра закрылась, сейвы ещё сохраняются и отправляются. Ход этой работы должен быть виден.</summary>
    public void ReturnFromGame()
    {
        if (!gameStarted || returned || LoadSettings().App.AfterGame != AfterGame.Show) return;
        returned = true;
        ShowWindow();
    }

    /// <summary>Вся работа после игры закончена. false — игра не запускалась.</summary>
    public bool EndGame(bool success)
    {
        if (!gameStarted) return false;
        // Окно уже возвращалось. Если игрок его снова убрал, мешать не нужно, но ошибку он должен увидеть.
        if (success) ReturnFromGame();
        else ShowWindow();
        gameStarted = false;
        return true;
    }

    public void AnnounceGame(ServerState? state)
    {
        Notify("Игра завершена", state == ServerState.Local ? "Сейвы сохранены на этом компьютере."
            : state is ServerState.Synchronized or ServerState.NewerOnServer
            ? "Сейвы сохранены и отправлены на сервер."
            : "Сейвы сохранены на этом компьютере и отправятся при следующем запуске с интернетом.");
        if (LoadSettings().App.AfterGame == AfterGame.Exit) Exit();
    }

    public event Action? PlayRequested;
    public void Play() => PlayRequested?.Invoke();

    public void Notify(string title, string text)
    {
        if (LoadSettings().App.Notifications) Tray?.Notify(title, text);
    }

    /// <summary>true, когда программа действительно завершается, а не прячется.</summary>
    public bool Exiting { get; private set; }

    public void Exit()
    {
        Exiting = true;
        Window?.Close();
        // Закрытие могли отменить: идёт игра или не сохранены настройки.
        Exiting = false;
    }

    /// <summary>Ставит программу и открывает её с нового места. Текущая копия закрывается.</summary>
    public void Install(bool desktopShortcut)
    {
        if (Busy) return;
        string exe;
        try { exe = Setup.Install(desktopShortcut); }
        catch (Exception ex) when (IsExpected(ex))
        {
            AppDialog.Tell(Window, "Установка не удалась", ex.Message);
            return;
        }
        if (!Setup.RunsInstalled)
        {
            StartInstalled(exe);
            Exit();
        }
    }

    public bool CanInstall => Updates.Supported && !Setup.RunsInstalled;

    /// <summary>Показывает готовый отчёт. Отправляет его только сам пользователь.</summary>
    public void Report(string? error, string? logFile)
    {
        var report = ErrorReport.Build(Paths, error, logFile);
        var box = new System.Windows.Controls.TextBox
        {
            Text = report, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 320,
            VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 12, 0, 0), FontSize = 12,
        };
        System.Windows.Automation.AutomationProperties.SetName(box, "Текст отчёта");
        var choice = AppDialog.Ask(Window, "Отчёт об ошибке",
            "Имена, адреса и пути заменены. Проверь текст перед отправкой: сообщения на GitHub видят все.",
            box, "Скопировать и открыть GitHub", "Скопировать", "Закрыть");
        if (choice is not (0 or 1)) return;
        try
        {
            CopyText(report);
            if (choice == 0) OpenUrl(ErrorReport.IssuesPage);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or System.ComponentModel.Win32Exception)
        {
            AppDialog.Tell(Window, "Не удалось скопировать", ex.Message);
        }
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
    public async Task ImportFromScript(AppSettings? app = null)
    {
        Settings imported;
        LauncherConfig config;
        bool copy;
        try
        {
            imported = await Task.Run(Script.ReadSettings);
            imported.App = app ?? LoadSettings().App;
            config = LauncherConfig.Resolve(imported, Paths);
            copy = Script.HasRepository && !HasRepository(config.Repository);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            AppDialog.Tell(Window, "Не удалось прочитать настройки скрипта", ex.Message);
            return;
        }

        var text = $"Игра: {config.GameExe}\n\n" + (copy
            ? $"Личный репозиторий будет скопирован в {config.Repository}. "
            : "Личный репозиторий уже есть, он останется как есть. ") +
            "Папка скрипта не изменится, им можно будет пользоваться и дальше, пока сейвы лежат в ветке main.";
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
