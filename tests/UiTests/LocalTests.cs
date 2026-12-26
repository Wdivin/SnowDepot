using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Windows.Controls;
using SnowDepot.App;

namespace SnowDepot.Tests;

/// <summary>Работа без GitHub: мастер, страницы, подключение и отключение.</summary>
public sealed partial class WindowTests
{
    /// <summary>Свой репозиторий без сервера и пустой сервер, к которому можно подключиться.</summary>
    static void MakeLocal(Sandbox box)
    {
        Directory.Move(box.Repo, Path.Combine(box.Root, "unused"));
        Directory.Move(box.Server, Path.Combine(box.Root, "unused.git"));
        Sandbox.Git(box.Root, "init", "--quiet", "--bare", "-b", "main", box.Server);
        File.WriteAllText(Path.Combine(box.Shared, "save.cfg"), "5");
        File.WriteAllText(Path.Combine(box.Shared, "CompleteSave.cfg"), SummaryTests.SaveText("level_us_16_01", rank: 27));
        new RepositorySetup(box.Paths, new SilentUi()).CreateLocal(LauncherConfig.Resolve(box.Settings, box.Paths));
    }

    [Fact]
    public Task Wizard_works_without_github() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        Directory.Move(box.Repo, Path.Combine(box.Root, "unused"));
        File.Delete(box.Paths.SettingsFile);
        File.WriteAllText(Path.Combine(box.Shared, "save.cfg"), "5");
        File.WriteAllText(Path.Combine(box.Shared, "CompleteSave.cfg"), SummaryTests.SaveText("level_us_16_01", rank: 27));
        var copies = Path.Combine(box.Root, "Другой диск", "Backups");
        using var screen = new Screen(box, null, [], copies);
        await screen.Until(() => screen.Shows("Где хранить сейвы?"), "место");
        screen.All<RadioButton>().Last().IsChecked = true;
        await screen.Click("Далее");
        Assert.True(screen.Shows("Где игра?"));
        // Выбор помнится и при возврате.
        await screen.Click("Назад");
        Assert.True(screen.All<RadioButton>().Last().IsChecked);
        await screen.Click("Далее");
        screen.Field("Файл игры").Text = box.GameExe;
        await screen.Click("Далее");
        Assert.True(screen.Shows("Копии на случай поломки"));
        Assert.Equal(copies, screen.Field("Папка копий").Text);
        await UiThread.Shot(screen.Window, "wizard-copies");
        screen.Field("Папка копий").Text = Path.Combine(box.Root, "SavesRepo?");
        await screen.Click("Готово");
        await screen.Until(() => !screen.Host.Busy && screen.All<TextBlock>().Any(x => x.Text.Contains("SavesRepo?")), "ошибка папки");
        Assert.False(File.Exists(box.Paths.SettingsFile));
        screen.Field("Папка копий").Text = copies;
        await screen.Click("Готово");
        await screen.Until(() => screen.Shows("Всё готово"), "готово");
        await UiThread.Shot(screen.Window, "wizard-local-done");
        Assert.Equal(copies, Settings.Load(box.Paths.SettingsFile).Folders.Backups);
        await screen.Click("На главную");
        await screen.Until(() => screen.Shows("Сейвы хранятся на этом компьютере") && screen.Shows("Копий пока нет"), "главная");
        await screen.Click("Играть");
        await screen.Until(() => screen.Tray.Messages.Any(x => x.Contains("Сейвы сохранены на этом компьютере.")), "игра");
        await screen.Until(() => screen.Shows("Последняя копия от"), "копия");
        await UiThread.Shot(screen.Window, "local-home");
        Assert.Equal("6", box.LocalSave);
        Assert.NotEmpty(Directory.GetFiles(copies, "*.zip", SearchOption.AllDirectories));
        Assert.Null(screen.FindButton("Проверить сервер"));
    });

    [Fact]
    public Task Pages_do_not_mention_a_server_that_is_not_there() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        MakeLocal(box);
        box.Run("play");
        using var screen = new Screen(box, "Создать", "Отмена", "Отмена", "Понятно");
        screen.Host.Go("history");
        await screen.Until(() => screen.Shows("На этом компьютере (2)") && screen.FindButton("Изменить деньги и опыт…")!.IsEnabled, "история");
        Clean();
        await UiThread.Shot(screen.Window, "local-history");
        screen.Host.Go("profiles");
        await screen.Until(() => screen.FindButton("Новый профиль…") is { IsEnabled: true }, "профили");
        screen.Opening = x => ((TextBox)FindIn(x, "Имя")).Text = "Маша";
        await screen.Click("Новый профиль…");
        await screen.Until(() => !screen.Host.Busy && screen.Shows("Играть: Маша") || screen.FindButton("Играть: Маша") is not null, "профиль создан");
        screen.Host.Go("profiles");
        await screen.Until(() => screen.All<ListBoxItem>().Count(x => x.Tag is ProfileInfo) == 2, "список");
        Clean();
        await UiThread.Shot(screen.Window, "local-profiles");
        var row = screen.All<ListBoxItem>().Single(x => x.Tag is ProfileInfo { Selected: false });
        row.IsSelected = true;
        await screen.Click("Удалить…");
        await screen.Click("Переименовать…");
        Assert.DoesNotContain(screen.Dialogs, x => x.Message.Contains("сервер") || x.Message.Contains("других компьютерах"));
        await screen.OpenSettings("Сервис");
        await screen.Click("Проверить настройки");
        await screen.Until(() => screen.Dialogs.Any(x => x.Title == "Всё готово к игре"), "проверка");
        Assert.DoesNotContain("сервер", screen.Dialogs[^1].Message);

        void Clean()
        {
            Assert.False(screen.Shows("Здесь и на сервере"));
            Assert.False(screen.Shows("Только здесь"));
            Assert.False(screen.Shows("Проверяю сервер…"));
            Assert.False(screen.Shows("Нет связи"));
        }
    });

    static object FindIn(AppDialog dialog, string name)
    {
        object? found = null;
        void Walk(System.Windows.DependencyObject x)
        {
            if (x is TextBox && System.Windows.Automation.AutomationProperties.GetName(x) == name) found = x;
            foreach (var child in System.Windows.LogicalTreeHelper.GetChildren(x).OfType<System.Windows.DependencyObject>()) Walk(child);
        }
        Walk(dialog);
        return found ?? throw new Xunit.Sdk.XunitException("Нет поля " + name);
    }

    [Fact]
    public Task Github_is_connected_and_disconnected() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        MakeLocal(box);
        using var screen = new Screen(box, "Создать репозиторий на GitHub", "Подключить", "Понятно", "Подключить", "Понятно", "Отмена", "Отключить", "Отмена");
        await screen.Until(() => screen.Shows("Сейвы хранятся на этом компьютере"), "главная");
        await UiThread.Shot(screen.Window, "local-home-new");
        var wrong = Path.Combine(box.Root, "нет.git");
        // Введённое не теряется ни после открытия сайта, ни после ошибки.
        screen.Opening = OnDialog;
        await screen.Click("Подключить GitHub…");
        await screen.Until(() => screen.Dialogs.Count == 5 && !screen.Host.Busy, "подключение");
        screen.Opening = null;
        Assert.Equal("https://github.com/new", Assert.Single(screen.Opened));
        Assert.Contains("Сервер не принял запрос", screen.Dialogs[2].Message);
        Assert.Contains("«Основной»", screen.Dialogs[4].Message);
        await ShotDialog(screen.Dialogs[3], "dialog-connect");
        await screen.Until(() => screen.Shows("На сервере те же сейвы"), "состояние");
        Assert.NotNull(screen.FindButton("Проверить сервер"));
        await screen.Click("Играть");
        await screen.Until(() => screen.Tray.Messages.Any(x => x.Contains("отправлены на сервер")), "игра");

        await screen.OpenSettings("Сервер");
        await screen.Until(() => screen.FindButton("Отключить GitHub…") is not null && screen.Shows(box.Server), "настройки");
        Assert.Null(screen.FindButton("Подключить GitHub…"));
        await UiThread.Shot(screen.Window, "tab-server-connected");
        await screen.Click("Отключить GitHub…");
        await screen.Until(() => screen.Dialogs.Count == 6, "отказ");
        await ShotDialog(screen.Dialogs[5], "dialog-disconnect");
        await screen.Click("Отключить GitHub…");
        await screen.Until(() => screen.FindButton("Подключить GitHub…") is not null && !screen.Host.Busy, "отключение");
        Assert.Null(screen.FindButton("Загрузить с сервера…"));
        await UiThread.Shot(screen.Window, "tab-server-local");
        // Прежний адрес уже подставлен.
        screen.Opening = x => Assert.Equal(box.Server, ((TextBox)FindIn(x, "Адрес репозитория")).Text);
        await screen.Click("Подключить GitHub…");
        await screen.Until(() => screen.Dialogs.Count == 8, "повторное подключение");
        screen.Host.Go("home");
        await screen.Until(() => screen.Shows("Сейвы хранятся на этом компьютере"), "снова только здесь");
        Assert.Equal("6", box.LocalSave);

        void OnDialog(AppDialog x)
        {
            screen.Opening = OnDialog;
            if (x.Title != "Подключить GitHub") return;
            var address = (TextBox)FindIn(x, "Адрес репозитория");
            Assert.Equal(screen.Dialogs.Count == 1 ? "" : wrong, address.Text);
            Assert.Equal(screen.Dialogs.Count > 1, x.Choices[0].IsEnabled);
            address.Text = screen.Dialogs.Count == 4 ? box.Server : wrong;
            Assert.True(x.Choices[0].IsEnabled);
        }
    });

    sealed class GitServer(byte[] data) : HttpMessageHandler
    {
        public bool Broken = true;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(Broken ? new(System.Net.HttpStatusCode.NotFound) : new HttpResponseMessage { Content = new ByteArrayContent(data) });
    }

    [Fact]
    public Task Missing_git_is_downloaded() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(archive.CreateEntry("cmd/git.exe").Open())) writer.Write("git");
        var data = stream.ToArray();
        var server = new GitServer(data);
        var git = new PortableGit(box.Paths, new UpdateTransfer(new HttpClient(server), TimeSpan.FromSeconds(5), TimeSpan.Zero),
            new("https://example.invalid/git.zip", data.Length, Convert.ToHexString(SHA256.HashData(data))));
        var path = Environment.GetEnvironmentVariable("PATH");
        GitEnvironment.SearchWindows = false;
        Environment.SetEnvironmentVariable("PATH", Environment.SystemDirectory);
        try
        {
            using (var screen = new Screen(box, null, ["Понятно"], null, git))
            {
                await screen.Until(() => screen.FindButton("Скачать Git") is not null, "нет Git");
                await UiThread.Shot(screen.Window, "home-no-git");
                await screen.Click("Скачать Git");
                await screen.Until(() => screen.Dialogs.Any(x => x.Title == "Git не скачан") && !screen.Host.Busy, "ошибка загрузки");
                await screen.Until(() => screen.FindButton("Скачать Git") is not null, "предложение после неудачи");
            }
            File.Delete(box.Paths.SettingsFile);
            Directory.Move(box.Repo, Path.Combine(box.Root, "unused"));
            using (var screen = new Screen(box, null, [], null, git))
            {
                await screen.Until(() => screen.Shows("Нужен Git"), "мастер");
                await UiThread.Shot(screen.Window, "wizard-no-git");
                await screen.Click("Скачать Git");
                await screen.Until(() => screen.Shows("Не удалось скачать Git"), "ошибка в мастере");
                server.Broken = false;
                await screen.Click("Скачать Git");
                await screen.Until(() => screen.Shows("Где хранить сейвы?"), "после загрузки");
            }
            Assert.EndsWith(Path.Combine("Git", "cmd"), Environment.GetEnvironmentVariable("PATH"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", path);
            GitEnvironment.SearchWindows = true;
        }
    });
}
