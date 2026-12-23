using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;

namespace SnowDepot.App;

/// <summary>Настройки. Изменения действуют только после сохранения.</summary>
sealed class SettingsPage : UserControl
{
    readonly AppHost host;
    readonly StackPanel content = new() { Margin = new Thickness(24, 20, 24, 8), MaxWidth = 760 };
    readonly TextBlock error = AppDialog.Styled("ErrorText", "");
    readonly Button save = new() { Content = "Сохранить", MinWidth = 110 };
    readonly Button revert = new() { Content = "Отменить изменения", Margin = new Thickness(8, 0, 0, 0) };

    // Каждое поле умеет показать значение из настроек и записать его обратно.
    readonly List<(Action<Settings> Load, Action<Settings> Store)> fields = [];
    readonly List<(TextBox Box, string Default)> folders = [];
    readonly List<Control> idleOnly = [];
    readonly TextBlock updateText = AppDialog.Styled("Secondary", "");
    readonly TextBlock address = AppDialog.Styled("Secondary", "");
    TextBox repository = null!;
    TextBox gameExe = null!;
    bool loading;

    public SettingsPage(AppHost host)
    {
        this.host = host;
        content.Children.Add(AppDialog.Styled("PageTitle", "Настройки"));
        BuildGame();
        BuildFolders();
        BuildRepository();
        BuildHistory();
        BuildApp();

        save.SetResourceReference(StyleProperty, "AccentButtonStyle");
        save.Click += async (_, _) => await Save();
        revert.Click += (_, _) => Load(host.LoadSettings());
        var bar = new StackPanel { Margin = new Thickness(24, 12, 24, 16), MaxWidth = 760 };
        error.Margin = new Thickness(0, 0, 0, 8);
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Assertive);
        bar.Children.Add(error);
        bar.Children.Add(Row(save, revert));
        var layout = new DockPanel();
        DockPanel.SetDock(bar, Dock.Bottom);
        layout.Children.Add(bar);
        layout.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false });
        Content = layout;

        Loaded += (_, _) =>
        {
            host.BusyChanged += ShowState;
            host.Updates.Changed += ShowUpdate;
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

    public bool Dirty { get; private set; }

    // ---- разделы ----

    void BuildGame()
    {
        var card = Card("Игра");
        gameExe = Text(card, "Файл игры", "Обычно SnowRunner.exe в папке Sources\\Bin.",
            x => x.Folders.GameExe, (x, v) => x.Folders.GameExe = v,
            Command("Выбрать…", ChooseGame), Command("Показать", () => OpenParent(gameExe.Text)));
        Text(card, "Рабочая папка", "Пусто — папка, где лежит файл игры.",
            x => x.Folders.GameWorkingDirectory, (x, v) => x.Folders.GameWorkingDirectory = v);
        Text(card, "Параметры запуска", null, x => x.Game.Arguments, (x, v) => x.Game.Arguments = v);
    }

    void BuildFolders()
    {
        var card = Card("Папки");
        var paths = host.Paths;
        Folder(card, "Сейвы игры", "Общая папка, откуда игра читает сохранения.", paths.DefaultSharedSaves,
            x => x.Folders.SharedSaves, (x, v) => x.Folders.SharedSaves = v);
        repository = Folder(card, "Личный репозиторий", "Твои сейвы и их история.", paths.DefaultRepository,
            x => x.Folders.Repository, (x, v) => x.Folders.Repository = v);
        Folder(card, "Логи", null, paths.DefaultLogs, x => x.Folders.Logs, (x, v) => x.Folders.Logs = v);
        card.Children.Add(Row(Command("Вернуть все папки по умолчанию", () =>
        {
            foreach (var (box, value) in folders) box.Text = value;
        })));
    }

    void BuildRepository()
    {
        var card = Card("Сервер сейвов");
        card.Children.Add(address);
        card.Children.Add(Row(Idle(Command("Загрузить с сервера…", () => AppHost.Start(Clone()))), Idle(Command("Скопировать из папки…", () => AppHost.Start(CopyRepository())))));
        Text(card, "Ветка", null, x => x.Git.Branch, (x, v) => x.Git.Branch = v ?? "");
        Text(card, "Имя сервера в Git", "Почти всегда origin.", x => x.Git.Remote, (x, v) => x.Git.Remote = v ?? "");
        Text(card, "Имя автора", "Пусто — из настроек Git.", x => x.Git.UserName, (x, v) => x.Git.UserName = v);
        Text(card, "Почта автора", "Пусто — из настроек Git. Видна всем, у кого есть доступ к репозиторию.", x => x.Git.UserEmail, (x, v) => x.Git.UserEmail = v);
        Text(card, "Название этого компьютера", $"Пусто — {Environment.MachineName}.", x => x.Git.ComputerName, (x, v) => x.Git.ComputerName = v);
        Text(card, "Подпись снимков", null, x => x.Git.CommitMessage, (x, v) => x.Git.CommitMessage = v ?? "");
        Number(card, "Сколько секунд ждать ответа сервера", x => x.Git.NetworkTimeoutSeconds, (x, v) => x.Git.NetworkTimeoutSeconds = v);
        Choice(card, "Если нет связи с сервером", x => x.Git.Offline, (x, v) => x.Git.Offline = v,
            (OfflinePolicy.Ask, "Спрашивать"), (OfflinePolicy.Play, "Играть офлайн"), (OfflinePolicy.Cancel, "Не запускать игру"));
        Choice(card, "Если на сервере более новые сейвы", x => x.Git.NewerServer, (x, v) => x.Git.NewerServer = v,
            (NewerServerPolicy.Replace, "Загружать сразу"), (NewerServerPolicy.Ask, "Спрашивать"));
    }

    void BuildHistory()
    {
        var card = Card("История сейвов");
        Check(card, "Сжимать историю, когда снимков становится много", x => x.History.Compact, (x, v) => x.History.Compact = v);
        Number(card, "Сжимать, когда снимков станет", x => x.History.MaxSnapshots, (x, v) => x.History.MaxSnapshots = v);
        Number(card, "Сколько последних оставлять", x => x.History.MinSnapshots, (x, v) => x.History.MinSnapshots = v);
        Choice(card, "Очистка места после сжатия", x => x.History.Cleanup, (x, v) => x.History.Cleanup = v,
            (CleanupMode.Full, "Полная, дольше"), (CleanupMode.Quick, "Быстрая"));
        Number(card, "Сколько хранить логов", x => x.Logs.Retention, (x, v) => x.Logs.Retention = v);
    }

    void BuildApp()
    {
        var card = Card("Приложение");
        Choice(card, "Тема", x => x.App.Theme, (x, v) => x.App.Theme = v,
            (AppTheme.System, "Как в Windows"), (AppTheme.Light, "Светлая"), (AppTheme.Dark, "Тёмная"));
        Choice(card, "Обновления", x => x.App.Updates, (x, v) => x.App.Updates = v,
            (UpdateChannel.Stable, "Обычные версии"), (UpdateChannel.Preview, "И тестовые версии"), (UpdateChannel.Off, "Не проверять"));
        Check(card, "Скачивать обновления сразу, ставить при выходе", x => x.App.DownloadUpdates, (x, v) => x.App.DownloadUpdates = v);
        updateText.Margin = new Thickness(0, 4, 0, 0);
        card.Children.Add(updateText);
        var tools = new List<Button> { Idle(Command("Проверить обновления", () => AppHost.Start(CheckUpdates()))), Idle(Command("Проверить настройки", () => AppHost.Start(CheckSettings()))) };
        if (host.Script.HasConfig) tools.Add(Idle(Command("Перенести из скрипта…", () => AppHost.Start(Import()))));
        tools.Add(Command("Открыть файл настроек", () => host.OpenFile(host.Paths.SettingsFile)));
        tools.Add(Command("Сбросить все настройки", ResetAll));
        card.Children.Add(Row([.. tools]));
    }

    // ---- действия ----

    void Load(Settings settings)
    {
        loading = true;
        foreach (var (load, _) in fields) load(settings);
        loading = false;
        Dirty = false;
        error.Text = "";
        ShowState();
        AppHost.Start(ShowAddress(settings));
    }

    async Task ShowAddress(Settings settings)
    {
        string? value = null;
        try
        {
            var config = LauncherConfig.Resolve(settings, host.Paths);
            if (AppHost.HasRepository(config.Repository))
                value = await Task.Run(new Overview(OverviewState.Ready, null, null, config).ReadServerAddress);
        }
        catch (LauncherException) { /* Ошибку покажет сохранение. */ }
        address.Text = value is null ? "Личный репозиторий ещё не загружен." : $"Адрес: {value}";
    }

    /// <summary>Значения с экрана. Неизвестные экрану поля берутся из файла.</summary>
    Settings Collect()
    {
        var settings = host.LoadSettings();
        foreach (var (_, store) in fields) store(settings);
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

    internal async Task<bool> Save()
    {
        error.Text = "";
        try
        {
            var settings = Collect();
            var config = Validate(settings);
            var warnings = PathGuard.Check(config, host.Paths, checkSharedContent: false).Warnings;
            if (warnings.Count > 0 && AppDialog.Ask(host.Window, "Папка в OneDrive",
                    string.Join("\n", warnings), null, "Всё равно сохранить", "Отмена") != 0) return false;
            if (!await OfferRepositoryCopy(config)) return false;
            host.SaveSettings(settings);
            Load(settings);
            return true;
        }
        catch (Exception ex) when (AppHost.IsExpected(ex) || ex is FormatException)
        {
            error.Text = ex.Message;
            return false;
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
            host.Run(() => { new RepositorySetup(host.Paths, host.Ui).Clone(target, config); return true; }));
    }

    /// <summary>Действие с репозиторием по значениям с экрана. После успеха они же и сохраняются.</summary>
    async Task Attempt(string failure, Func<LauncherConfig, Task> action)
    {
        try
        {
            var settings = Collect();
            var config = Validate(settings);
            await action(config);
            host.SaveSettings(settings);
            Load(settings);
        }
        catch (Exception ex) when (AppHost.IsExpected(ex) || ex is FormatException)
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
            LauncherResult.Success => "Игра, папки, личный репозиторий и сервер проверены.",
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
                "Поля вернутся к исходным значениям. Сейвы и папки не изменятся. Чтобы сброс подействовал, нажми «Сохранить».",
                null, "Сбросить", "Отмена") != 0) return;
        var defaults = new Settings();
        // Игру пришлось бы искать заново, а «по умолчанию» для неё не бывает.
        defaults.Folders.GameExe = gameExe.Text;
        loading = true;
        foreach (var (load, _) in fields) load(defaults);
        loading = false;
        Changed();
    }

    /// <summary>Перед уходом со страницы. false — остаться.</summary>
    public bool Leave()
    {
        if (!Dirty) return true;
        switch (AppDialog.Ask(host.Window, "Сохранить изменения?", "Настройки изменены, но не сохранены.", null, "Сохранить", "Не сохранять", "Отмена"))
        {
            case 0:
                // Перенос репозитория требует времени, поэтому тогда сохранение завершается на самой странице.
                var saving = Save();
                return saving.IsCompletedSuccessfully && saving.Result;
            case 1:
                Load(host.LoadSettings());
                return true;
            default: return false;
        }
    }

    void ChooseGame()
    {
        var dialog = new OpenFileDialog { Title = "Файл игры", Filter = "Программы (*.exe)|*.exe", FileName = "SnowRunner.exe" };
        if (Path.GetDirectoryName(gameExe.Text) is { Length: > 0 } folder && Directory.Exists(folder)) dialog.InitialDirectory = folder;
        if (dialog.ShowDialog(host.Window) == true) gameExe.Text = dialog.FileName;
    }

    void OpenParent(string file)
    {
        if (Path.GetDirectoryName(file) is { Length: > 0 } folder) host.OpenFolder(folder);
    }

    // ---- состояние ----

    void Changed()
    {
        if (loading) return;
        Dirty = true;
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

    StackPanel Card(string title)
    {
        var panel = new StackPanel();
        panel.Children.Add(AppDialog.Styled("CardTitle", title));
        var card = new Border { Child = panel };
        card.SetResourceReference(StyleProperty, "Card");
        content.Children.Add(card);
        return panel;
    }

    static WrapPanel Row(params Button[] buttons)
    {
        var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var button in buttons)
        {
            button.Margin = new Thickness(0, 0, 8, 8);
            row.Children.Add(button);
        }
        return row;
    }

    static Button Command(string text, Action action)
    {
        var button = new Button { Content = text };
        button.Click += (_, _) => action();
        return button;
    }

    Button Idle(Button button)
    {
        idleOnly.Add(button);
        return button;
    }

    static void Label(Panel card, string title, string? hint)
    {
        var label = AppDialog.Styled("Text", title);
        label.Margin = new Thickness(0, 10, 0, 0);
        card.Children.Add(label);
        if (hint is not null) card.Children.Add(AppDialog.Styled("Secondary", hint));
    }

    TextBox Text(Panel card, string title, string? hint, Func<Settings, string?> get, Action<Settings, string?> set, params Button[] buttons)
    {
        Label(card, title, hint);
        var box = new TextBox { Margin = new Thickness(0, 4, 0, 0) };
        AutomationProperties.SetName(box, title);
        box.TextChanged += (_, _) => Changed();
        card.Children.Add(box);
        if (buttons.Length > 0)
        {
            foreach (var button in buttons) AutomationProperties.SetName(button, $"{title}: {button.Content}");
            card.Children.Add(Row(buttons));
        }
        fields.Add((x => box.Text = get(x) ?? "", x => set(x, string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim())));
        return box;
    }

    /// <summary>В настройки папка по умолчанию записывается пустой: тогда она верна и в другом профиле.</summary>
    TextBox Folder(Panel card, string title, string? hint, string standard, Func<Settings, string?> get, Action<Settings, string?> set)
    {
        TextBox box = null!;
        var reset = Command("По умолчанию", () => box.Text = standard);
        box = Text(card, title, hint, x => get(x) ?? standard,
            (x, v) => set(x, v is null || v.TrimEnd('\\').Equals(standard, StringComparison.OrdinalIgnoreCase) ? null : v),
            Command("Изменить…", () =>
            {
                var dialog = new OpenFolderDialog { Title = title };
                if (Directory.Exists(box.Text)) dialog.InitialDirectory = box.Text;
                if (dialog.ShowDialog(host.Window) == true) box.Text = dialog.FolderName;
            }),
            Command("Открыть", () => host.OpenFolder(box.Text)), reset);
        box.TextChanged += (_, _) => reset.IsEnabled = !box.Text.Equals(standard, StringComparison.OrdinalIgnoreCase);
        folders.Add((box, standard));
        return box;
    }

    void Number(Panel card, string title, Func<Settings, int> get, Action<Settings, int> set)
    {
        Label(card, title, null);
        var box = new TextBox { Margin = new Thickness(0, 4, 0, 0), Width = 120, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(box, title);
        box.TextChanged += (_, _) => Changed();
        card.Children.Add(box);
        fields.Add((x => box.Text = get(x).ToString(), x => set(x, int.TryParse(box.Text, out var value)
            ? value
            : throw new FormatException($"«{title}»: нужно целое число."))));
    }

    void Check(Panel card, string title, Func<Settings, bool> get, Action<Settings, bool> set)
    {
        var box = new CheckBox { Content = title, Margin = new Thickness(0, 8, 0, 0) };
        box.Click += (_, _) => Changed();
        card.Children.Add(box);
        fields.Add((x => box.IsChecked = get(x), x => set(x, box.IsChecked == true)));
    }

    void Choice<T>(Panel card, string title, Func<Settings, T> get, Action<Settings, T> set, params (T Value, string Text)[] options) where T : struct
    {
        Label(card, title, null);
        var box = new ComboBox { Margin = new Thickness(0, 4, 0, 0), MinWidth = 260, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(box, title);
        foreach (var (_, text) in options) box.Items.Add(text);
        box.SelectionChanged += (_, _) => Changed();
        card.Children.Add(box);
        fields.Add((x => box.SelectedIndex = Array.FindIndex(options, o => o.Value.Equals(get(x))), x => set(x, options[box.SelectedIndex].Value)));
    }
}
