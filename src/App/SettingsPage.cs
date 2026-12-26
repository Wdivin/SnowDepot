using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;

namespace SnowDepot.App;

/// <summary>Настройки по вкладкам. Изменения действуют только после сохранения.</summary>
sealed class SettingsPage : UserControl
{
    /// <summary>Поле умеет показать значение из настроек и записать его обратно.</summary>
    sealed record FieldBinding(TabItem Tab, Action<Settings> Load, Action<Settings> Store);

    readonly AppHost host;
    readonly TabControl tabs = new() { Margin = new Thickness(24, 0, 24, 0) };
    readonly TextBlock error = AppDialog.Styled("ErrorText", "");
    readonly Button save;
    readonly Button revert;

    readonly List<FieldBinding> fields = [];
    readonly List<(TextBox Box, string Default)> folders = [];
    readonly List<Control> idleOnly = [];
    readonly TextBlock updateText = AppDialog.Styled("Secondary", "");
    readonly StackPanel separate = new();
    readonly WrapPanel load;
    readonly WrapPanel connect;
    readonly WrapPanel disconnect;
    readonly TextBlock address = AppDialog.Styled("Secondary", "");
    TabItem current = null!;
    TabItem history = null!;
    SnapshotCard snapshots = null!;
    TextBox gameExe = null!;
    bool loading;

    public SettingsPage(AppHost host)
    {
        this.host = host;
        save = FormParts.Command("Сохранить", () => AppHost.Start(Save()), accent: true);
        revert = FormParts.Command("Отменить изменения", () => Load(host.LoadSettings()));
        load = FormParts.Row(Idle(FormParts.Command("Загрузить с сервера…", () => AppHost.Start(Clone()))),
            Idle(FormParts.Command("Скопировать из папки…", () => AppHost.Start(CopyRepository()))));
        connect = FormParts.Row(Idle(FormParts.Command("Подключить GitHub…", () => AppHost.Start(ChangeServer(ServerDialogs.Connect)))));
        disconnect = FormParts.Row(Idle(FormParts.Command("Отключить GitHub…", () => AppHost.Start(ChangeServer(ServerDialogs.Disconnect)))));
        BuildGame(Tab("Игра"));
        BuildFolders(Tab("Папки"));
        BuildServer(Tab("Сервер"));
        BuildHistory(Tab("История"));
        BuildWindow(Tab("Окно"));
        BuildUpdates(Tab("Обновления"));
        BuildService(Tab("Сервис"));
        BuildAbout(Tab("О программе"));
        tabs.SelectedItem = tabs.Items.Cast<TabItem>().FirstOrDefault(x => (string)x.Header == host.SettingsTab) ?? tabs.Items[0];
        tabs.SelectionChanged += (_, e) =>
        {
            // Событие приходит и от списков внутри вкладки.
            if (e.Source != tabs || tabs.SelectedItem is not TabItem { Header: string name }) return;
            host.SettingsTab = name;
            ShowSnapshots();
        };

        var title = AppDialog.Styled("PageTitle", "Настройки");
        title.Margin = new Thickness(24, 20, 24, 8);
        var bar = new StackPanel { Margin = new Thickness(24, 8, 24, 12) };
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Assertive);
        bar.Children.Add(error);
        bar.Children.Add(FormParts.Row(save, revert));
        var layout = new DockPanel();
        DockPanel.SetDock(title, Dock.Top);
        DockPanel.SetDock(bar, Dock.Bottom);
        layout.Children.Add(title);
        layout.Children.Add(bar);
        layout.Children.Add(tabs);
        Content = layout;

        Loaded += (_, _) =>
        {
            host.BusyChanged += ShowState;
            host.Updates.Changed += ShowUpdate;
            // Пока страница была закрыта, файл мог изменить мастер или главная.
            if (!Dirty) Load(host.LoadSettings());
            else ShowSnapshots();
            ShowState();
            ShowUpdate();
        };
        Unloaded += (_, _) =>
        {
            host.BusyChanged -= ShowState;
            host.Updates.Changed -= ShowUpdate;
        };
        Load(host.LoadSettings());
    }

    /// <summary>Изменены настройки этого компьютера.</summary>
    bool changed;

    public bool Dirty => changed || snapshots.Dirty;

    // ---- вкладки ----

    StackPanel Tab(string title)
    {
        var content = new StackPanel { Margin = new Thickness(0, 12, 12, 0), MaxWidth = 860, HorizontalAlignment = HorizontalAlignment.Stretch };
        current = new TabItem
        {
            Header = title,
            Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false },
        };
        tabs.Items.Add(current);
        return content;
    }

    void BuildGame(StackPanel tab)
    {
        var card = FormParts.Card(tab, "Запуск");
        gameExe = Text(card, "Файл игры", "Обычно SnowRunner.exe в папке Sources\\Bin",
            x => x.Folders.GameExe, (x, v) => x.Folders.GameExe = v,
            FormParts.Command("Выбрать…", () => ChooseGame(host, gameExe)), FormParts.Command("Показать", () => OpenParent(gameExe.Text)));
        Text(card, "Рабочая папка", "Пусто — папка, где лежит игра",
            x => x.Folders.GameWorkingDirectory, (x, v) => x.Folders.GameWorkingDirectory = v);
        Text(card, "Параметры запуска", null, x => x.Game.Arguments, (x, v) => x.Game.Arguments = v);

        card = FormParts.Card(tab, "Перед игрой");
        Choice(card, "Если нет связи с сервером", x => x.Git.Offline, (x, v) => x.Git.Offline = v,
            (OfflinePolicy.Ask, "Спрашивать"), (OfflinePolicy.Play, "Играть офлайн"), (OfflinePolicy.Cancel, "Не запускать игру"));
        Number(card, "Ждать ответа сервера, секунд", null, x => x.Git.NetworkTimeoutSeconds, (x, v) => x.Git.NetworkTimeoutSeconds = v);
        Choice(card, "Если на сервере сейвы новее", x => x.Git.NewerServer, (x, v) => x.Git.NewerServer = v,
            (NewerServerPolicy.Replace, "Загружать сразу"), (NewerServerPolicy.Ask, "Спрашивать"));
    }

    void BuildFolders(StackPanel tab)
    {
        var card = FormParts.Card(tab);
        var paths = host.Paths;
        Folder(card, "Сейвы игры", "Общая папка, откуда игра читает сохранения", paths.DefaultSharedSaves,
            x => x.Folders.SharedSaves, (x, v) => x.Folders.SharedSaves = v);
        Folder(card, "Личный репозиторий", "Твои сейвы и их история", paths.DefaultRepository,
            x => x.Folders.Repository, (x, v) => x.Folders.Repository = v);
        Folder(card, "Копии сейвов", "Архивы, которые делаются перед игрой", paths.DefaultBackups,
            x => x.Folders.Backups, (x, v) => x.Folders.Backups = v);
        Folder(card, "Логи", null, paths.DefaultLogs, x => x.Folders.Logs, (x, v) => x.Folders.Logs = v);
        card.Children.Add(FormParts.Row(FormParts.Command("Вернуть все папки по умолчанию", () =>
        {
            foreach (var (box, value) in folders) box.Text = value;
        })));
    }

    void BuildServer(StackPanel tab)
    {
        var card = FormParts.Card(tab, "Репозиторий с сейвами");
        card.Children.Add(address);
        card.Children.Add(load);
        card.Children.Add(connect);
        card.Children.Add(disconnect);
        separate.Children.Add(AppDialog.Styled("Secondary", "Первый профиль лежит в ветке main. Его можно перенести в свою, как у остальных."));
        separate.Children.Add(FormParts.Row(Idle(FormParts.Command("Перенести из main…", () => AppHost.Start(Separate())))));
        separate.Margin = new Thickness(0, 12, 0, 0);
        separate.Visibility = Visibility.Collapsed;
        card.Children.Add(separate);

        card = FormParts.Card(tab, "Подпись сейвов");
        Text(card, "Название этого компьютера", $"Пусто — {Environment.MachineName}", x => x.Git.ComputerName, (x, v) => x.Git.ComputerName = v);
        Text(card, "Имя автора", "Пусто — из настроек Git", x => x.Git.UserName, (x, v) => x.Git.UserName = v);
        Text(card, "Почта автора", "Пусто — из настроек Git", x => x.Git.UserEmail, (x, v) => x.Git.UserEmail = v);
    }

    void BuildHistory(StackPanel tab)
    {
        history = current;
        snapshots = new SnapshotCard(host, tab, ShowState);

        var card = FormParts.Card(tab, "На этом компьютере");
        Check(card, "Делать копию перед каждой игрой", x => x.History.Copies, (x, v) => x.History.Copies = v);
        var (count, days) = FormParts.Pair(card, "Сколько копий хранить", "не дольше, дней", "Удалять старше, дней");
        Number(count, "Сколько копий хранить", x => x.History.CopyCount, (x, v) => x.History.CopyCount = v);
        Number(days, "Удалять старше, дней", x => x.History.CopyDays, (x, v) => x.History.CopyDays = v);
        Choice(card, "Очистка места после сжатия", x => x.History.Cleanup, (x, v) => x.History.Cleanup = v,
            (CleanupMode.Full, "Полная, дольше"), (CleanupMode.Quick, "Быстрая"));
        Text(card, "Подпись снимков", null, x => x.Git.CommitMessage, (x, v) => x.Git.CommitMessage = v ?? "");
    }

    void BuildWindow(StackPanel tab)
    {
        var card = FormParts.Card(tab);
        Choice(card, "Тема", x => x.App.Theme, (x, v) => x.App.Theme = v,
            (AppTheme.System, "Как в Windows"), (AppTheme.Light, "Светлая"), (AppTheme.Dark, "Тёмная"));
        Choice(card, "Во время игры", x => x.App.DuringGame, (x, v) => x.App.DuringGame = v,
            (GameWindow.Tray, "Прятать к часам"), (GameWindow.Minimize, "Сворачивать"), (GameWindow.Keep, "Не трогать окно"));
        Choice(card, "После игры", x => x.App.AfterGame, (x, v) => x.App.AfterGame = v,
            (AfterGame.Show, "Показать окно"), (AfterGame.Tray, "Не показывать"), (AfterGame.Exit, "Закрыть SnowDepot"));
        Check(card, "Крестик прячет окно к часам, а не закрывает SnowDepot", x => x.App.CloseToTray, (x, v) => x.App.CloseToTray = v);
        Check(card, "При запуске спрашивать, кто играет, если профилей несколько", x => x.App.AskProfile, (x, v) => x.App.AskProfile = v);
        Check(card, "Показывать уведомления", x => x.App.Notifications, (x, v) => x.App.Notifications = v);
    }

    void BuildUpdates(StackPanel tab)
    {
        var card = FormParts.Card(tab);
        Choice(card, "Какие версии предлагать", x => x.App.Updates, (x, v) => x.App.Updates = v,
            (UpdateChannel.Stable, "Обычные"), (UpdateChannel.Preview, "И тестовые"), (UpdateChannel.Off, "Не проверять"));
        Check(card, "Скачивать сразу, ставить при выходе", x => x.App.DownloadUpdates, (x, v) => x.App.DownloadUpdates = v);
        updateText.Margin = new Thickness(0, 8, 0, 0);
        card.Children.Add(updateText);
        card.Children.Add(FormParts.Row(Idle(FormParts.Command("Проверить сейчас", () => AppHost.Start(CheckUpdates())))));
    }

    void BuildService(StackPanel tab)
    {
        var card = FormParts.Card(tab, "Проверка и журнал");
        card.Children.Add(FormParts.Row(Idle(FormParts.Command("Проверить настройки", () => AppHost.Start(CheckSettings())))));
        Number(card, "Сколько хранить логов", null, x => x.Logs.Retention, (x, v) => x.Logs.Retention = v);

        if (host.CanInstall)
        {
            card = FormParts.Card(tab, "Установка");
            card.Children.Add(AppDialog.Styled("Secondary", "Ярлыки в меню «Пуск» и на рабочем столе. Настройки и сейвы останутся на месте."));
            card.Children.Add(FormParts.Row(Idle(FormParts.Command("Установить на этот компьютер", () => { if (Leave()) host.Install(desktopShortcut: true); }))));
        }

        card = FormParts.Card(tab, "Настройки целиком");
        var tools = new List<Button>();
        if (host.Script.HasConfig) tools.Add(Idle(FormParts.Command("Перенести из скрипта…", () => AppHost.Start(Import()))));
        tools.Add(FormParts.Command("Открыть файл настроек", () => host.OpenFile(host.Paths.SettingsFile)));
        tools.Add(FormParts.Command("Сбросить все настройки", ResetAll));
        card.Children.Add(FormParts.Row([.. tools]));
    }

    void BuildAbout(StackPanel tab)
    {
        var card = FormParts.Card(tab, "SnowDepot " + UpdateService.Display(App.CurrentVersion));
        card.Children.Add(AppDialog.Styled("Text", "Автор: " + About.Author));
        foreach (var text in new[] { About.Terms, About.Unofficial })
        {
            var block = AppDialog.Styled("Text", text);
            block.Margin = new Thickness(0, 8, 0, 0);
            card.Children.Add(block);
        }
        card.Children.Add(FormParts.Row(
            FormParts.Command("Страница проекта", () => host.OpenUrl(About.Project)),
            FormParts.Command("Лицензия MIT", () => About.ShowLicense(host.Window))));
    }

    // ---- действия ----

    /// <summary>Правила сжатия сверяются с сервером, поэтому читаются, только когда их видно.</summary>
    void ShowSnapshots()
    {
        if (IsLoaded && tabs.SelectedItem == history) AppHost.Start(snapshots.Load(host.LoadSettings()));
    }

    void Load(Settings settings)
    {
        loading = true;
        foreach (var field in fields) field.Load(settings);
        loading = false;
        changed = false;
        error.Text = "";
        snapshots.Discard();
        ShowSnapshots();
        ShowState();
        AppHost.Start(ShowAddress(settings));
    }

    async Task Separate()
    {
        if (!Leave() || await SeparateDialog.Run(host) is not true) return;
        await ShowAddress(host.LoadSettings());
    }

    /// <summary>Подключение могло записать подпись, поэтому поля читаются заново.</summary>
    async Task ChangeServer(Func<AppHost, Task> action)
    {
        if (!Leave()) return;
        await action(host);
        Load(host.LoadSettings());
    }

    async Task ShowAddress(Settings settings)
    {
        var (inMain, onlyHere, exists) = (false, false, false);
        string? value = null;
        try
        {
            var config = LauncherConfig.Resolve(settings, host.Paths);
            if (AppHost.HasRepository(config.Repository))
            {
                exists = true;
                (onlyHere, value) = await Task.Run(() => Overview.ReadServer(config));
                inMain = (await Task.Run(() => Overview.Read(host.Paths))).InMain;
            }
        }
        catch (LauncherException) { /* Ошибку покажет сохранение. */ }
        separate.Visibility = inMain ? Visibility.Visible : Visibility.Collapsed;
        load.Visibility = onlyHere ? Visibility.Collapsed : Visibility.Visible;
        connect.Visibility = onlyHere ? Visibility.Visible : Visibility.Collapsed;
        disconnect.Visibility = exists && !onlyHere && !inMain ? Visibility.Visible : Visibility.Collapsed;
        address.Text = onlyHere ? "Сейвы хранятся только на этом компьютере. С GitHub можно играть на нескольких компьютерах, а сейвы не пропадут при поломке диска."
            : value is null ? "Личный репозиторий ещё не загружен." : $"Адрес: {value}";
    }

    /// <summary>Значения с экрана. Неизвестные экрану поля берутся из файла.</summary>
    Settings Collect(TabItem? only = null)
    {
        var settings = host.LoadSettings();
        foreach (var field in fields)
            if (only is null || field.Tab == only) field.Store(settings);
        return settings;
    }

    LauncherConfig Validate(Settings settings)
    {
        var config = LauncherConfig.Resolve(settings, host.Paths);
        PathGuard.Check(config, host.Paths, checkSharedContent: !File.Exists(host.Paths.SessionRecordFile)).ThrowIfInvalid();
        if (config.GameExe.Length > 0 && !File.Exists(config.GameExe))
            throw new LauncherException($"Файл игры не найден: {config.GameExe}");
        return config;
    }

    /// <summary>Открывает вкладку с ошибкой: виновата та, чьи значения не проходят проверку сами по себе.</summary>
    void ShowError(Exception problem)
    {
        error.Text = problem.Message;
        foreach (TabItem tab in tabs.Items)
        {
            try { Validate(Collect(tab)); }
            catch (Exception ex) when (IsInvalid(ex))
            {
                if (ex.Message != problem.Message) continue;
                tabs.SelectedItem = tab;
                return;
            }
        }
    }

    static bool IsInvalid(Exception ex) => AppHost.IsExpected(ex) || ex is FormatException;

    Task<bool>? saving;

    internal Task<bool> Save() => saving = SaveNow();

    async Task<bool> SaveNow()
    {
        error.Text = "";
        try
        {
            var limits = CollectLimits();
            var settings = Collect();
            var config = Validate(settings);
            var warnings = PathGuard.Check(config, host.Paths, checkSharedContent: false).Warnings;
            if (warnings.Count > 0 && AppDialog.Ask(host.Window, "Папка в OneDrive",
                    string.Join("\n", warnings), null, "Всё равно сохранить", "Отмена") != 0) return false;
            if (!await OfferRepositoryCopy(config)) return false;
            host.SaveSettings(settings);
            changed = false;
            if (limits.Count > 0 && await snapshots.Save(limits) is { } problem)
            {
                tabs.SelectedItem = history;
                error.Text = "Настройки снимков не сохранены. " + problem;
                ShowState();
                return false;
            }
            Load(settings);
            return true;
        }
        catch (Exception ex) when (IsInvalid(ex))
        {
            ShowError(ex);
            return false;
        }
    }

    IReadOnlyDictionary<string, SnapshotLimits> CollectLimits()
    {
        try { return snapshots.Collect(); }
        catch (Exception ex) when (IsInvalid(ex))
        {
            tabs.SelectedItem = history;
            throw;
        }
    }

    /// <summary>При смене папки репозитория сейвы не должны молча остаться в старой.</summary>
    async Task<bool> OfferRepositoryCopy(LauncherConfig next)
    {
        string current;
        try { current = LauncherConfig.Resolve(host.LoadSettings(), host.Paths).Repository; }
        catch (LauncherException) { return true; }
        if (current.Equals(next.Repository, StringComparison.OrdinalIgnoreCase) ||
            !AppHost.HasRepository(current) || AppHost.HasRepository(next.Repository)) return true;
        switch (AppDialog.Ask(host.Window, "Перенести личный репозиторий?",
            $"Сейчас он в папке {current}. Копия появится в {next.Repository}, прежняя папка останется.",
            null, "Скопировать", "Только сменить папку", "Отмена"))
        {
            case 0:
                await Copy(current, next);
                return true;
            case 1: return true;
            default: return false;
        }
    }

    Task Copy(string source, LauncherConfig target) =>
        host.Run(() => { new RepositorySetup(host.Paths, host.Ui).CopyFrom(source, target); return true; });

    async Task CopyRepository()
    {
        var dialog = new OpenFolderDialog { Title = "Папка с личным репозиторием" };
        if (dialog.ShowDialog(host.Window) != true) return;
        await Attempt("Репозиторий не скопирован", config => Copy(dialog.FolderName, config));
    }

    async Task Clone()
    {
        var box = new TextBox { Margin = new Thickness(0, 12, 0, 0) };
        AutomationProperties.SetName(box, "Адрес репозитория");
        if (AppDialog.Ask(host.Window, "Загрузить личный репозиторий",
                "Вставь адрес репозитория с сейвами. Если нужен вход, Git откроет своё окно.", box, "Загрузить", "Отмена") != 0) return;
        var target = box.Text;
        await Attempt("Репозиторий не загружен", config =>
            host.Run(() => new RepositorySetup(host.Paths, host.Ui).Clone(target, config)), (settings, branch) => settings.Git.Branch = branch);
    }

    /// <summary>Действие с репозиторием по значениям с экрана. После успеха они же и сохраняются.</summary>
    Task Attempt(string failure, Func<LauncherConfig, Task> action) => Attempt(failure, async config =>
    {
        await action(config);
        return true;
    }, (_, _) => { });

    async Task Attempt<T>(string failure, Func<LauncherConfig, Task<T>> action, Action<Settings, T> store)
    {
        // Действие перечитает страницу, а правила сжатия записываются отдельно.
        if (snapshots.Dirty && !await Save()) return;
        try
        {
            var settings = Collect();
            var config = Validate(settings);
            store(settings, await action(config));
            host.SaveSettings(settings);
            Load(settings);
        }
        catch (Exception ex) when (IsInvalid(ex))
        {
            AppDialog.Tell(host.Window, failure, ex.Message);
        }
    }

    async Task CheckSettings()
    {
        if (Dirty && !await Save()) return;
        var launcher = new Launcher(host.Paths, host.Ui);
        var result = await host.Run(launcher.Check);
        AppDialog.Tell(host.Window, result == LauncherResult.Success ? "Всё готово к игре" : "Есть проблема", result switch
        {
            LauncherResult.Success => connect.Visibility == Visibility.Visible ? "Игра, папки и личный репозиторий проверены." : "Игра, папки, личный репозиторий и сервер проверены.",
            LauncherResult.RecoveryRequired => "Прошлая игра не завершена. Восстановить её можно на главной.",
            _ => launcher.LastError ?? "Подробности в журнале.",
        });
    }

    async Task CheckUpdates()
    {
        var app = host.LoadSettings().App;
        await host.Updates.Check(app.Updates == UpdateChannel.Off ? UpdateChannel.Stable : app.Updates, app.DownloadUpdates);
    }

    async Task Import()
    {
        if (!Leave()) return;
        await host.ImportFromScript();
        Load(host.LoadSettings());
    }

    void ResetAll()
    {
        if (AppDialog.Ask(host.Window, "Сбросить все настройки?",
                "Поля на всех вкладках вернутся к исходным значениям. Сейвы, папки и правила сжатия профилей не изменятся. Чтобы сброс подействовал, нажми «Сохранить».",
                null, "Сбросить", "Отмена") != 0) return;
        var defaults = new Settings();
        // Игру пришлось бы искать заново, а «по умолчанию» для неё не бывает.
        defaults.Folders.GameExe = gameExe.Text;
        loading = true;
        foreach (var field in fields) field.Load(defaults);
        loading = false;
        Changed();
    }

    /// <summary>Перед уходом со страницы. false — остаться.</summary>
    /// <param name="saved">Выполняется, если сохранение потребовало времени и потом удалось.</param>
    public bool Leave(Action? saved = null)
    {
        // «Сохранить» уже нажали, спрашивать о том же нечего.
        if (saving is { IsCompleted: false }) return Wait(saving);
        if (!Dirty) return true;
        switch (AppDialog.Ask(host.Window, "Сохранить изменения?", "Настройки изменены, но не сохранены.", null, "Сохранить", "Не сохранять", "Отмена"))
        {
            case 0:
                // Запись на сервер и перенос репозитория требуют времени, поэтому завершаются на самой странице.
                return Wait(Save());
            case 1:
                Load(host.LoadSettings());
                return true;
            default: return false;
        }

        bool Wait(Task<bool> task)
        {
            if (task.IsCompletedSuccessfully) return task.Result;
            AppHost.Start(Continue());
            return false;

            async Task Continue()
            {
                if (await task) saved?.Invoke();
            }
        }
    }

    internal static void ChooseGame(AppHost host, TextBox box)
    {
        var dialog = new OpenFileDialog { Title = "Файл игры", Filter = "Программы (*.exe)|*.exe", FileName = "SnowRunner.exe" };
        if (Path.GetDirectoryName(box.Text) is { Length: > 0 } folder && Directory.Exists(folder)) dialog.InitialDirectory = folder;
        if (dialog.ShowDialog(host.Window) == true) box.Text = dialog.FileName;
    }

    void OpenParent(string file)
    {
        if (Path.GetDirectoryName(file) is { Length: > 0 } folder) host.OpenFolder(folder);
    }

    // ---- состояние ----

    void Changed()
    {
        if (loading) return;
        changed = true;
        ShowState();
    }

    void ShowState()
    {
        save.IsEnabled = revert.IsEnabled = Dirty && !host.Busy;
        foreach (var control in idleOnly) control.IsEnabled = !host.Busy;
    }

    void ShowUpdate() => updateText.Text = $"Версия {UpdateService.Display(App.CurrentVersion)}. " +
        (host.Updates.Supported ? host.Updates.Text : "Запущено из папки разработки, обновления отключены.");

    // ---- поля ----

    Button Idle(Button button)
    {
        idleOnly.Add(button);
        return button;
    }

    void Bind(Action<Settings> load, Action<Settings> store) => fields.Add(new(current, load, store));

    TextBox Text(Panel card, string title, string? hint, Func<Settings, string?> get, Action<Settings, string?> set, params Button[] buttons)
    {
        var box = FormParts.Field(card, title, hint, new TextBox(), buttons);
        box.TextChanged += (_, _) => Changed();
        Bind(x => box.Text = get(x) ?? "", x => set(x, string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim()));
        return box;
    }

    /// <summary>В настройки папка по умолчанию записывается пустой: тогда она верна и в другом профиле.</summary>
    void Folder(Panel card, string title, string? hint, string standard, Func<Settings, string?> get, Action<Settings, string?> set)
    {
        TextBox box = null!;
        var reset = FormParts.Command("По умолчанию", () => box.Text = standard);
        box = Text(card, title, hint, x => get(x) ?? standard,
            (x, v) => set(x, v is null || v.TrimEnd('\\').Equals(standard, StringComparison.OrdinalIgnoreCase) ? null : v),
            FormParts.Command("Изменить…", () =>
            {
                var dialog = new OpenFolderDialog { Title = title };
                if (Directory.Exists(box.Text)) dialog.InitialDirectory = box.Text;
                if (dialog.ShowDialog(host.Window) == true) box.Text = dialog.FolderName;
            }),
            FormParts.Command("Открыть", () => host.OpenFolder(box.Text)), reset);
        box.TextChanged += (_, _) => reset.IsEnabled = !box.Text.Equals(standard, StringComparison.OrdinalIgnoreCase);
        folders.Add((box, standard));
    }

    void Number(Panel card, string title, string? hint, Func<Settings, int> get, Action<Settings, int> set)
    {
        Number(FormParts.Field(card, title, hint, new TextBox { Width = 120, HorizontalAlignment = HorizontalAlignment.Left }), title, get, set);
    }

    void Number(TextBox box, string title, Func<Settings, int> get, Action<Settings, int> set)
    {
        box.TextChanged += (_, _) => Changed();
        Bind(x => box.Text = get(x).ToString(), x => set(x, int.TryParse(box.Text, out var value)
            ? value
            : throw new FormatException($"«{title}»: нужно целое число.")));
    }

    void Check(Panel card, string title, Func<Settings, bool> get, Action<Settings, bool> set)
    {
        var box = new CheckBox { Content = title, Margin = new Thickness(0, 4, 0, 4) };
        box.Click += (_, _) => Changed();
        card.Children.Add(box);
        Bind(x => box.IsChecked = get(x), x => set(x, box.IsChecked == true));
    }

    void Choice<T>(Panel card, string title, Func<Settings, T> get, Action<Settings, T> set, params (T Value, string Text)[] options) where T : struct
    {
        var box = FormParts.Field(card, title, null, new ComboBox { MinWidth = 260, HorizontalAlignment = HorizontalAlignment.Left });
        foreach (var (_, text) in options) box.Items.Add(text);
        box.SelectionChanged += (_, _) => Changed();
        Bind(x => box.SelectedIndex = Array.FindIndex(options, o => o.Value.Equals(get(x))), x => set(x, options[box.SelectedIndex].Value));
    }
}
