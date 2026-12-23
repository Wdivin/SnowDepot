using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SnowDepot.App;

namespace SnowDepot.Tests;

public sealed class WindowTests
{
    /// <summary>Окно над изолированным профилем. Диалоги отвечают заранее заданными кнопками.</summary>
    sealed class Screen : IDisposable
    {
        public readonly Sandbox Box;
        public readonly AppHost Host;
        public readonly MainWindow Window;
        public readonly List<AppDialog> Dialogs = [];
        readonly Queue<string> answers = [];

        public Screen(Sandbox box, params string[] answers)
        {
            Box = box;
            foreach (var answer in answers) this.answers.Enqueue(answer);
            // Игра наследует среду этого процесса.
            Environment.SetEnvironmentVariable("PUBLIC", box.Paths.PublicRoot);
            AppDialog.Override = dialog =>
            {
                Dialogs.Add(dialog);
                Assert.True(this.answers.Count > 0, $"Неожиданный вопрос: {dialog.Title}. {dialog.Message}");
                var answer = this.answers.Dequeue();
                return answer.Length == 0 ? -1 : dialog.Choices.Select(x => (string)x.Content).ToList() is var texts && texts.Contains(answer)
                    ? texts.IndexOf(answer)
                    : throw new Xunit.Sdk.XunitException($"Нет кнопки «{answer}» в «{dialog.Title}»: {string.Join(", ", texts)}");
            };
            Host = new AppHost(box.Paths, new UpdateController(null)) { Quiet = true };
            Window = new MainWindow(Host);
            UiThread.ShowHidden(Window);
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

        public bool Shows(string text) => All<TextBlock>().Any(x => x.Text.Contains(text));
        public Button? FindButton(string text) => All<Button>().FirstOrDefault(x => x.Content as string == text);
        public TextBox Field(string name) => All<TextBox>().Single(x => AutomationProperties.GetName(x) == name);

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
                Assert.True(DateTime.UtcNow < end, $"Не дождались: {what}. На экране: " +
                    string.Join(" | ", All<TextBlock>().Select(x => x.Text).Where(x => x.Length > 0)));
                await Task.Delay(30);
            }
        }

        public void Dispose()
        {
            // Незаконченная операция держит файлы профиля.
            Assert.False(Host.Busy);
            if (Window.CurrentPage is SettingsPage { Dirty: true }) answers.Enqueue("Не сохранять");
            Window.Close();
            AppDialog.Override = null;
            Assert.Empty(answers);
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
        await screen.Until(() => screen.Shows("На сервере есть более новые сейвы."), "состояние сервера");
        File.WriteAllText(box.HoldFile, "");
        await screen.Click("Играть");
        await screen.Until(() => screen.Shows("Игра запущена"), "запуск игры");
        await UiThread.Shot(screen.Window, "game");
        Assert.False(screen.FindButton("Играть")!.IsEnabled);

        // Во время игры окно не закрывается.
        screen.Answer("Понятно");
        screen.Window.Close();
        Assert.True(screen.Window.IsVisible);

        File.Delete(box.HoldFile);
        await screen.Until(() => screen.Shows("Совпадают с сервером."), "конец игры");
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
        await screen.Until(() => screen.Shows("Нет связи с сервером."), "состояние сервера");
        await screen.Click("Играть");
        await screen.Until(() => screen.Dialogs.Count == 1 && !screen.Host.Busy, "вопрос");
        await screen.Until(() => screen.Shows("Нет связи с сервером."), "обновление состояния");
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
        await screen.Until(() => screen.Shows("Совпадают с сервером.") && !screen.Host.Busy, "конец игры");
        Assert.Equal("3", box.ServerSave);
        box.AssertClean();
    });

    [Fact]
    public Task Failure_offers_a_retry() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        using var screen = new Screen(box, "Повторить", "Закрыть");
        await screen.Until(() => screen.Shows("Совпадают с сервером."), "состояние");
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
        await screen.Until(() => screen.Shows("Совпадают с сервером."), "восстановление");
        Assert.Equal("8", box.ServerSave);
        box.AssertClean();
    });

    [Fact]
    public Task Script_is_imported_from_the_home_page() => UiThread.Run(async () =>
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
        await screen.Until(() => screen.Shows("Совпадают с сервером."), "перенос");
        await ShotDialog(screen.Dialogs[0], "dialog-import");
        Assert.True(Directory.Exists(Path.Combine(script.Repository, ".git")));
        Assert.Equal(box.GameExe, Settings.Load(box.Paths.SettingsFile).Folders.GameExe);
    });

    [Fact]
    public Task Settings_are_checked_and_saved() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        using var screen = new Screen(box);
        screen.Host.Go("settings");
        await screen.Until(() => screen.Shows("Адрес: "), "адрес сервера");
        await UiThread.Shot(screen.Window, "settings");
        Assert.False(screen.FindButton("Сохранить")!.IsEnabled);

        var count = screen.Field("Сжимать, когда снимков станет");
        count.Text = "много";
        Assert.False(await screen.Settings.Save());
        Assert.True(screen.Shows("нужно целое число"));
        count.Text = "1";
        Assert.False(await screen.Settings.Save());
        count.Text = "5";
        var logs = screen.Field("Логи");
        logs.Text = Path.Combine(box.Root, "MyLogs");
        Assert.True(await screen.Settings.Save());
        var saved = Settings.Load(box.Paths.SettingsFile);
        Assert.Equal((5, logs.Text), (saved.History.MaxSnapshots, saved.Folders.Logs));

        await screen.Click("Вернуть все папки по умолчанию");
        Assert.True(await screen.Settings.Save());
        Assert.Null(Settings.Load(box.Paths.SettingsFile).Folders.Logs);
    });

    [Fact]
    public Task Unsaved_settings_are_not_lost_silently() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        using var screen = new Screen(box, "Отмена", "Сохранить");
        screen.Host.Go("settings");
        await screen.Until(() => screen.Shows("Адрес: "), "адрес сервера");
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
        screen.Host.Go("settings");
        await screen.Until(() => screen.Shows("Адрес: "), "адрес сервера");
        var target = Path.Combine(box.Root, "moved");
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
        screen.Host.Go("settings");
        await screen.Until(() => screen.Shows("Адрес: "), "адрес сервера");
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
        screen.Host.Go("settings");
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
        screen.Host.Go("settings");
        await screen.Until(() => screen.All<TextBox>().Any(), "поля");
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
        await screen.Until(() => screen.Shows("Совпадают с сервером."), "состояние");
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
