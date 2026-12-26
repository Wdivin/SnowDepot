using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SnowDepot.App;

namespace SnowDepot.Tests;

public sealed partial class WindowTests
{
    /// <summary>Окно над изолированным профилем. Диалоги отвечают заранее заданными кнопками.</summary>
    sealed class Screen : IDisposable
    {
        public readonly Sandbox Box;
        public readonly AppHost Host;
        public readonly MainWindow Window;
        public readonly List<AppDialog> Dialogs = [];
        /// <summary>Действия игрока в следующем диалоге до нажатия кнопки.</summary>
        public Action<AppDialog>? Opening;
        readonly Queue<string> answers = [];
        bool failed;

        public readonly FakeTray Tray = new();
        public readonly List<string> Opened = [];
        public string? Copied;
        readonly PowerGuard power;

        public Screen(Sandbox box, params string[] answers) : this(box, null, answers) { }

        public Screen(Sandbox box, UpdateController? updates, string[] answers, string? copies = null, PortableGit? git = null)
        {
            Box = box;
            foreach (var answer in answers) this.answers.Enqueue(answer);
            // Игра наследует среду этого процесса.
            Environment.SetEnvironmentVariable("PUBLIC", box.Paths.PublicRoot);
            AppDialog.Override = dialog =>
            {
                Dialogs.Add(dialog);
                var opening = Opening;
                Opening = null;
                opening?.Invoke(dialog);
                Assert.True(this.answers.Count > 0, $"Неожиданный вопрос: {dialog.Title}. {dialog.Message}");
                var answer = this.answers.Dequeue();
                return answer.Length == 0 ? -1 : dialog.Choices.Select(x => (string)x.Content).ToList() is var texts && texts.Contains(answer)
                    ? texts.IndexOf(answer)
                    : throw new Xunit.Sdk.XunitException($"Нет кнопки «{answer}» в «{dialog.Title}»: {string.Join(", ", texts)}");
            };
            Host = new AppHost(box.Paths, updates ?? new UpdateController(null))
            {
                Quiet = true,
                Tray = Tray,
                Setup = new Installation(new InstallLocations(Path.Combine(box.Root, "Programs"), Path.Combine(box.Root, "Start"),
                    Path.Combine(box.Root, "Desktop"), @"Software\SnowDepot-tests-" + Path.GetFileName(box.Root)), box.GameExe),
                OpenUrl = Opened.Add,
                OtherDisk = _ => copies,
                Git = git ?? PortableGit.CreateDefault(box.Paths),
                CopyText = text => Copied = text,
                StartInstalled = Opened.Add,
            };
            Window = new MainWindow(Host);
            power = new PowerGuard(Host, Window);
            UiThread.ShowHidden(Window);
        }

        public async Task OpenSettings(string tab)
        {
            Host.Go("settings");
            await Until(() => All<TabControl>().Any(), "вкладки");
            Tab(tab);
        }

        public void Answer(string text) => answers.Enqueue(text);
        public SettingsPage Settings => Assert.IsType<SettingsPage>(Window.CurrentPage);

        public IEnumerable<T> All<T>() where T : DependencyObject => Descend(Window).OfType<T>();

        static IEnumerable<DependencyObject> Descend(DependencyObject parent)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is UIElement { Visibility: not Visibility.Visible }) continue;
                yield return child;
                foreach (var deeper in Descend(child)) yield return deeper;
            }
        }

        public void Tab(string name)
        {
            var tabs = All<TabControl>().Single();
            tabs.SelectedItem = tabs.Items.Cast<TabItem>().Single(x => (string)x.Header == name);
            Window.UpdateLayout();
        }

        public bool Shows(string text) => All<TextBlock>().Any(x => x.Text.Contains(text));
        public Button? FindButton(string text) => All<Button>().FirstOrDefault(x => x.Content as string == text);
        public TextBox Field(string name)
        {
            Window.UpdateLayout();
            return All<TextBox>().Single(x => AutomationProperties.GetName(x) == name);
        }

        public async Task Click(string text)
        {
            await Until(() => FindButton(text) is { IsEnabled: true }, $"кнопка «{text}»");
            FindButton(text)!.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }

        public async Task Until(Func<bool> condition, string what)
        {
            var end = DateTime.UtcNow.AddSeconds(30);
            while (!condition())
            {
                failed = DateTime.UtcNow >= end;
                Assert.False(failed, $"Не дождались: {what}. На экране: " +
                    string.Join(" | ", All<TextBlock>().Select(x => x.Text).Where(x => x.Length > 0)));
                await Task.Delay(30);
            }
        }

        public void Dispose()
        {
            // Незаконченная операция держит файлы профиля.
            Assert.False(Host.Busy);
            if (Window.CurrentPage is SettingsPage { Dirty: true }) answers.Enqueue("Не сохранять");
            Host.Exit();
            power.Dispose();
            AppDialog.Override = null;
            // Непрошедшее ожидание важнее оставшихся ответов.
            if (!failed) Assert.Empty(answers);
        }
    }

    static void AddRealSave(Sandbox box, string level = "level_us_16_01", int rank = 27) =>
        box.PushFromOther(saves => File.WriteAllText(Path.Combine(saves, "CompleteSave.cfg"), SummaryTests.SaveText(level, rank: rank)));

    [Fact]
    public Task Play_from_the_window() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        AddRealSave(box);
        using var screen = new Screen(box);
        await screen.Until(() => screen.Shows("На сервере 1 новый снимок"), "состояние сервера");
        File.WriteAllText(box.HoldFile, "");
        await screen.Click("Играть");
        await screen.Until(() => screen.Shows("Игра запущена"), "запуск игры");

        // На время игры окно прячется, а закрыть его нельзя.
        Assert.False(screen.Window.IsVisible);
        screen.Host.Exit();
        Assert.True(screen.Host.Busy);
        Assert.Contains(screen.Tray.Messages, x => x.Contains("продолжает работать"));
        screen.Window.Show();
        await UiThread.Shot(screen.Window, "game");
        Assert.False(screen.FindButton("Играть")!.IsEnabled);

        File.Delete(box.HoldFile);
        await screen.Until(() => screen.Shows("На сервере те же сейвы"), "конец игры");
        Assert.True(screen.Shows("Вашингтон, Бухта Солес"));
        Assert.Equal("1", box.ServerSave);
        box.AssertClean();
        await UiThread.Shot(screen.Window, "home");
    });

    [Fact]
    public Task Declined_offline_game_is_not_an_error() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        AddRealSave(box);
        box.Run("play");
        box.Disconnect();
        using var screen = new Screen(box, "Отмена");
        await screen.Until(() => screen.Shows("Нет связи с сервером"), "состояние сервера");
        await screen.Click("Играть");
        await screen.Until(() => screen.Dialogs.Count == 1 && !screen.Host.Busy, "вопрос");
        await screen.Until(() => screen.Shows("Нет связи с сервером"), "обновление состояния");
        await ShotDialog(screen.Dialogs[0], "dialog-offline");
        Assert.Equal("1", box.LocalSave);
    });

    [Fact]
    public Task Conflict_shows_both_saves_and_can_be_postponed() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        AddRealSave(box);
        box.Run("play");
        box.Disconnect();
        box.Run("play", 0, "Y");
        box.Connect();
        AddRealSave(box, "level_ru_08_02", 30);
        using var screen = new Screen(box, "");
        await screen.Click("Играть");
        await screen.Until(() => screen.Dialogs.Count == 1 && !screen.Host.Busy, "вопрос");
        await ShotDialog(screen.Dialogs[0], "dialog-conflict");
        Assert.True(box.HasOfflineMark);
        Assert.Equal("2", box.LocalSave);

        screen.Answer("Оставить офлайн");
        await screen.Click("Играть");
        await screen.Until(() => screen.Shows("На сервере те же сейвы") && !screen.Host.Busy, "конец игры");
        Assert.Equal("3", box.ServerSave);
        box.AssertClean();
    });

    [Fact]
    public Task Failure_offers_a_retry() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        using var screen = new Screen(box, "Повторить", "Закрыть");
        await screen.Until(() => screen.Shows("На сервере те же сейвы"), "состояние");
        File.Delete(box.GameExe);
        await screen.Click("Играть");
        await screen.Until(() => screen.Dialogs.Count == 2 && !screen.Host.Busy, "две ошибки");
        Assert.Contains(box.GameExe, screen.Dialogs[0].Message);
        await screen.Until(() => screen.Shows("Пока нельзя играть"), "пояснение");
        await UiThread.Shot(screen.Window, "problem");
    });

    [Fact]
    public Task Interrupted_session_is_recovered() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        var id = Sandbox.NewId();
        Directory.Move(box.Shared, box.Temporary("original", id));
        box.CopySaves(box.Shared, "8");
        box.WriteManifest(id, "GameRunning");
        using var screen = new Screen(box);
        await screen.Until(() => screen.Shows("Прошлая игра не завершена"), "предупреждение");
        await UiThread.Shot(screen.Window, "interrupted");
        await screen.Click("Только восстановить");
        await screen.Until(() => screen.Shows("На сервере те же сейвы"), "восстановление");
        Assert.Equal("8", box.ServerSave);
        box.AssertClean();
    });

    [Fact]
    public Task Script_is_imported_by_the_wizard() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        var script = new ScriptImport(box.Paths);
        Directory.CreateDirectory(Path.GetDirectoryName(script.ConfigFile)!);
        Directory.Move(box.Repo, script.Repository);
        File.Delete(box.Paths.SettingsFile);
        File.WriteAllText(script.ConfigFile, $"@{{ GameExePath = '{box.GameExe}'; GameWorkingDir = '{box.Root}'; CompactHistory = $true }}");
        using var screen = new Screen(box, "Перенести");
        await screen.Until(() => screen.Shows("Найден Snowrunner-Starter"), "предложение");
        await UiThread.Shot(screen.Window, "import");
        await screen.Click("Перенести");
        await screen.Until(() => screen.Shows("Всё готово"), "перенос");
        await screen.Click("На главную");
        await screen.Until(() => screen.Shows("На сервере те же сейвы"), "главная");
        await ShotDialog(screen.Dialogs[0], "dialog-import");
        Assert.True(Directory.Exists(Path.Combine(script.Repository, ".git")));
        Assert.Equal(box.GameExe, Settings.Load(box.Paths.SettingsFile).Folders.GameExe);
    });

    [Fact]
    public Task Settings_are_checked_and_saved() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        using var screen = new Screen(box);
        await screen.OpenSettings("История");
        Assert.False(screen.FindButton("Сохранить")!.IsEnabled);

        await screen.Until(() => screen.Shows("Пока не общие"), "правила сжатия");
        var count = screen.Field("Сжимать, когда снимков станет");
        count.Text = "много";
        screen.Tab("Окно");
        Assert.False(await screen.Settings.Save());
        Assert.True(screen.Shows("нужно целое число"));
        // Вкладка с ошибкой открывается сама.
        Assert.Equal("История", screen.Host.SettingsTab);
        count.Text = "1";
        Assert.False(await screen.Settings.Save());
        count.Text = "5";
        screen.Tab("Папки");
        var logs = screen.Field("Логи");
        logs.Text = Path.Combine(box.Root, "MyLogs");
        Assert.True(await screen.Settings.Save());
        var saved = Settings.Load(box.Paths.SettingsFile);
        Assert.Equal(logs.Text, saved.Folders.Logs);
        // Правила сжатия записаны на сервер, а не в настройки этого компьютера.
        Assert.Equal(3, saved.History.MaxSnapshots);
        Assert.Contains("\"Max\": 5", Sandbox.Git(box.Server, "show", "snowdepot/profiles:profiles.json"));

        await screen.Click("Вернуть все папки по умолчанию");
        Assert.True(await screen.Settings.Save());
        Assert.Null(Settings.Load(box.Paths.SettingsFile).Folders.Logs);
    });

    [Fact]
    public Task Unsaved_settings_are_not_lost_silently() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        using var screen = new Screen(box, "Отмена", "Сохранить");
        await screen.OpenSettings("История");
        screen.Field("Подпись снимков").Text = "Другая";
        screen.Host.Go("home");
        Assert.True(screen.Settings.Dirty);
        screen.Host.Go("home");
        Assert.IsType<HomePage>(screen.Window.CurrentPage);
        Assert.Equal("Другая", Settings.Load(box.Paths.SettingsFile).Git.CommitMessage);
    });

    [Fact]
    public Task Changing_the_repository_folder_offers_a_copy() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        using var screen = new Screen(box, "Отмена", "Скопировать");
        await screen.OpenSettings("Сервер");
        var target = Path.Combine(box.Root, "moved");
        screen.Tab("Папки");
        screen.Field("Личный репозиторий").Text = target;
        Assert.False(await screen.Settings.Save());
        Assert.True(await screen.Settings.Save());
        Assert.Equal(box.Head, Sandbox.Git(target, "rev-parse", "HEAD"));
        Assert.Equal(target, Settings.Load(box.Paths.SettingsFile).Folders.Repository);
    });

    [Fact]
    public Task Reset_keeps_the_game_and_waits_for_saving() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        using var screen = new Screen(box, "Сбросить");
        await screen.OpenSettings("Сервер");
        screen.Tab("Сервис");
        await screen.Click("Сбросить все настройки");
        Assert.Equal("Integration", Settings.Load(box.Paths.SettingsFile).Git.CommitMessage);
        Assert.True(await screen.Settings.Save());
        var saved = Settings.Load(box.Paths.SettingsFile);
        Assert.Equal(("Auto-save", box.GameExe), (saved.Git.CommitMessage, saved.Folders.GameExe));
    });

    [Fact]
    public Task Settings_check_reports_the_result() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        using var screen = new Screen(box, "Понятно");
        await screen.OpenSettings("Сервис");
        await screen.Click("Проверить настройки");
        await screen.Until(() => screen.Dialogs.Count == 1 && !screen.Host.Busy, "результат");
        Assert.Equal("Всё готово к игре", screen.Dialogs[0].Title);
        screen.Host.Go("log");
        await UiThread.Shot(screen.Window, "log");
    });

    [Fact]
    public Task Broken_settings_file_is_kept() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        File.WriteAllText(box.Paths.SettingsFile, "{ \"SchemaVersion\": 99 }");
        using var screen = new Screen(box);
        await screen.OpenSettings("Игра");
        screen.Field("Файл игры").Text = box.GameExe;
        Assert.True(await screen.Settings.Save());
        Assert.Contains("99", File.ReadAllText(box.Paths.SettingsFile + ".bad"));
    });

    [Fact]
    public Task Themes_are_applied() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        AddRealSave(box);
        box.Run("play");
        using var screen = new Screen(box);
        await screen.Until(() => screen.Shows("На сервере те же сейвы"), "состояние");
        foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
        {
            AppHost.ApplyTheme(theme);
            await UiThread.Shot(screen.Window, "home-" + theme);
            Assert.Equal(theme == AppTheme.Dark ? ThemeMode.Dark : ThemeMode.Light, Application.Current.ThemeMode);
        }
        AppHost.ApplyTheme(AppTheme.System);
    });

    static async Task ShotDialog(AppDialog dialog, string name)
    {
        UiThread.ShowHidden(dialog);
        await UiThread.Shot(dialog, name);
        dialog.Close();
    }
}
