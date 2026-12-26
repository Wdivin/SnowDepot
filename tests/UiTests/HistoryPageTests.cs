using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using SnowDepot.App;

namespace SnowDepot.Tests;

/// <summary>Страница «История» и плашка обновления.</summary>
public sealed partial class WindowTests
{
    static async Task OpenHistory(Screen screen, string tab, int index)
    {
        screen.Host.Go("history");
        await screen.Until(() => screen.All<TabControl>().Any() && screen.All<TextBlock>().Any(x => x.Text.StartsWith("Текущие")), "список");
        SelectVariant(screen, tab, index);
    }

    static void SelectVariant(Screen screen, string tab, int index)
    {
        var tabs = screen.All<TabControl>().Single();
        tabs.SelectedItem = tabs.Items.Cast<TabItem>().Single(x => ((string)x.Header).StartsWith(tab));
        screen.Window.UpdateLayout();
        screen.All<TabControl>().Single();
        ((ListBox)((DockPanel)((TabItem)tabs.SelectedItem).Content).Children[1]).SelectedIndex = index;
    }

    [Fact]
    public Task Saves_are_restored_from_history() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        box.Settings.History.Compact = false;
        box.SaveSettings();
        AddRealSave(box);
        box.Run("play");
        AddRealSave(box, "level_ru_08_02", 30);
        box.Run("play");
        using var screen = new Screen(box, "Вернуть");
        await OpenHistory(screen, "Снимки", 0);
        Assert.False(screen.FindButton("Вернуть эти сейвы…")!.IsEnabled);
        SelectVariant(screen, "Снимки", 2);
        await screen.Until(() => screen.Shows("Вашингтон, Бухта Солес") && screen.All<TextBlock>().All(x => x.Text != "…"), "подробности");
        await UiThread.Shot(screen.Window, "history");
        await screen.Click("Вернуть эти сейвы…");
        await screen.Until(() => screen.Shows("возвращены и отправлены на сервер"), "возврат");
        await ShotDialog(screen.Dialogs[0], "dialog-restore");
        await screen.Until(() => screen.Shows("возврат к прежним"), "новый снимок");
        Assert.Contains("level_us_16_01", Sandbox.Git(box.Server, "show", "main:remote/CompleteSave.cfg"));
        await UiThread.Shot(screen.Window, "history-restored");
    });

    [Fact]
    public Task Money_and_experience_are_changed_from_history() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        AddRealSave(box);
        box.Run("play");
        using var screen = new Screen(box, "Отмена", "Изменить", "Отмена", "Отмена");
        await OpenHistory(screen, "Снимки", 1);
        await screen.Until(() => screen.FindButton("Изменить деньги и опыт…") is { IsEnabled: true }, "подробности");
        await UiThread.Shot(screen.Window, "history-edit");

        // Без изменений кнопка выключена, а закрытый диалог ничего не меняет.
        await screen.Click("Изменить деньги и опыт…");
        await screen.Until(() => screen.Dialogs.Count == 1, "диалог");
        Assert.False(screen.Dialogs[0].Choices[0].IsEnabled);
        Assert.Contains("Вашингтон, Бухта Солес", screen.Dialogs[0].Message);

        await screen.Until(() => screen.FindButton("Изменить деньги и опыт…") is { IsEnabled: true }, "подробности");
        screen.Opening = dialog =>
        {
            var editor = Find<ProgressEditor>(dialog);
            var boxes = Descendants<TextBox>(editor).ToArray();
            var rank = Descendants<ComboBox>(editor).Single();
            rank.SelectedItem = 10;
            Assert.Equal("11800", boxes[1].Text);
            boxes[1].Text = "13 700";
            Assert.Equal(11, rank.SelectedItem);
            boxes[0].Text = "много";
            Assert.False(dialog.Choices[0].IsEnabled);
            boxes[0].Text = "-5";
            Assert.False(dialog.Choices[0].IsEnabled);
            boxes[0].Text = "250 000";
            Assert.True(dialog.Choices[0].IsEnabled);
        };
        await screen.Click("Изменить деньги и опыт…");
        await screen.Until(() => screen.Shows("Деньги и опыт изменены, сейвы отправлены"), "правка");
        await ShotDialog(screen.Dialogs[1], "dialog-edit");
        await screen.Until(() => screen.Shows("изменены вручную") && screen.Shows($"Ранг 11, {250_000:N0} $"), "новый снимок");
        Assert.Contains("\"money\":250000,\"rank\":11,\"experience\":13700", Sandbox.Git(box.Server, "show", "main:remote/CompleteSave.cfg"));
        await UiThread.Shot(screen.Window, "history-edited");

        // Возврат к прежнему рангу возвращает и прежний опыт.
        screen.Opening = dialog =>
        {
            var editor = Find<ProgressEditor>(dialog);
            var rank = Descendants<ComboBox>(editor).Single();
            rank.SelectedItem = 5;
            rank.SelectedItem = 11;
            Assert.Equal("13700", Descendants<TextBox>(editor).ElementAt(1).Text);
            Assert.False(dialog.Choices[0].IsEnabled);
        };
        await screen.Until(() => screen.FindButton("Изменить деньги и опыт…") is { IsEnabled: true }, "подробности");
        await screen.Click("Изменить деньги и опыт…");
        await screen.Until(() => screen.Dialogs.Count == 3, "диалог");

        // Менять предлагается то, что новее: сейвы с сервера загружаются до вопроса.
        AddRealSave(box, "level_ru_08_02", 30);
        await screen.Until(() => screen.FindButton("Изменить деньги и опыт…") is { IsEnabled: true }, "подробности");
        await screen.Click("Изменить деньги и опыт…");
        await screen.Until(() => screen.Dialogs.Count == 4, "диалог");
        Assert.Contains("Белозерские Пашни, Институт", screen.Dialogs[3].Message);
        Assert.Contains("только что загружены", screen.Dialogs[3].Message);
        await ShotDialog(screen.Dialogs[3], "dialog-edit-loaded");

        static T Find<T>(DependencyObject parent) => Descendants<T>(parent).First();
        static IEnumerable<T> Descendants<T>(DependencyObject parent)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
            {
                if (child is T found) yield return found;
                foreach (var deeper in Descendants<T>(child)) yield return deeper;
            }
        }
    });

    [Fact]
    public Task Server_state_is_visible_and_saves_are_synchronized() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        AddRealSave(box);
        using var screen = new Screen(box);
        await screen.Until(() => screen.Shows("более новые сейвы"), "новые сейвы на сервере");
        await UiThread.Shot(screen.Window, "server-newer");
        await screen.Click("Загрузить");
        await screen.Until(() => screen.Shows("На сервере те же сейвы") && screen.Shows("Вашингтон, Бухта Солес"), "загрузка");
        Assert.Null(screen.FindButton("Загрузить"));
        await UiThread.Shot(screen.Window, "server-same");

        AddRealSave(box, "level_ru_08_02", 30);
        await OpenHistory(screen, "Снимки", 0);
        await screen.Until(() => screen.FindButton("Загрузить") is not null, "новые сейвы на сервере");
        await UiThread.Shot(screen.Window, "history-newer");
        await screen.Click("Загрузить");
        await screen.Until(() => screen.Shows("Загружены более новые") && screen.Shows("Белозерские Пашни, Институт"), "загрузка");
        await screen.Until(() => screen.Shows("На сервере те же сейвы"), "состояние");

        box.Disconnect();
        await screen.Click("Проверить сервер");
        await screen.Until(() => screen.Shows("Нет связи с сервером"), "нет связи");
        File.WriteAllText(box.RepoSave, "5");
        Sandbox.Git(box.Repo, "commit", "--quiet", "-am", "офлайн");
        box.Connect();
        await screen.Click("Проверить сервер");
        await screen.Until(() => screen.Shows("ещё не отправлены"), "неотправленные");
        await UiThread.Shot(screen.Window, "history-unsent");
        await screen.Click("Отправить");
        await screen.Until(() => screen.Shows("Сейвы отправлены на сервер.") && screen.Shows("На сервере те же сейвы"), "отправка");
        Assert.Equal("5", box.ServerSave);
        await UiThread.Shot(screen.Window, "history-sent");
    });

    /// <summary>Те же страницы с вымышленными данными: снимки для README.</summary>
    [Fact]
    public Task Pictures_for_the_readme() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        box.Settings.Git.ComputerName = "ДОМ";
        box.SaveSettings();
        (string Level, int Rank, long Money, string Computer, string Date)[] games =
        [
            ("level_us_01_01", 9, 184_300, "ДОМ", "2026-12-12T21:40:00"),
            ("level_us_02_01", 14, 412_750, "НОУТБУК", "2026-12-14T19:05:00"),
            ("level_ru_02_01", 18, 655_200, "ДОМ", "2026-12-17T22:15:00"),
            ("level_ru_08_02", 21, 903_480, "НОУТБУК", "2026-12-19T20:30:00"),
            ("level_us_16_01", 23, 1_142_900, "ДОМ", "2026-12-21T23:10:00"),
        ];
        foreach (var (level, rank, money, computer, date) in games)
        {
            File.WriteAllText(Path.Combine(box.RepoSaves, "CompleteSave.cfg"), SummaryTests.SaveText(level, money, rank));
            Sandbox.Git(box.Repo, "add", "-A");
            Environment.SetEnvironmentVariable("GIT_COMMITTER_DATE", date);
            try { Sandbox.Git(box.Repo, ["commit", "--quiet", .. date == games[0].Date ? ["--amend"] : Array.Empty<string>(), "-m", $"SnowRunner [{computer}] [player] [2026-12-01_12-00-00]"]); }
            finally { Environment.SetEnvironmentVariable("GIT_COMMITTER_DATE", null); }
        }
        Sandbox.Git(box.Repo, "push", "--quiet", "--force", "origin", "main");

        using var screen = new Screen(box);
        await screen.Until(() => screen.Shows("На сервере те же сейвы"), "состояние сервера");
        CheckNames(screen);
        await UiThread.Shot(screen.Window, "readme-home");
        await OpenHistory(screen, "Снимки", 1);
        await screen.Until(() => screen.Shows("Вашингтон, Бухта Солес") && screen.All<TextBlock>().All(x => x.Text != "…"), "подробности");
        CheckNames(screen);
        await UiThread.Shot(screen.Window, "readme-history");

        static void CheckNames(Screen screen) => Assert.DoesNotContain(screen.All<TextBlock>(),
            x => x.Text.Contains(Environment.MachineName, StringComparison.OrdinalIgnoreCase));
    });

    [Fact]
    public Task Copy_is_deleted_after_a_question() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        box.Run("play");
        using var screen = new Screen(box, "Отмена", "Удалить");
        await OpenHistory(screen, "Копии", 0);
        await UiThread.Shot(screen.Window, "history-copies");
        await screen.Click("Удалить…");
        Assert.Single(Directory.GetFiles(box.Paths.DefaultBackups));
        await screen.Click("Удалить…");
        await screen.Until(() => screen.Shows("Удалено"), "удаление");
        Assert.Empty(Directory.GetFiles(box.Paths.DefaultBackups));
    });

    [Fact]
    public Task History_without_a_repository_explains_itself() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        File.Delete(box.Paths.SettingsFile);
        using var screen = new Screen(box);
        Directory.Move(box.Repo, Path.Combine(box.Root, "unused"));
        box.SaveSettings();
        screen.Host.Go("history");
        await screen.Until(() => screen.Shows("История появится"), "пояснение");
        Assert.False(screen.FindButton("Вернуть эти сейвы…")!.IsEnabled);
    });

    /// <summary>Выпуск, который отдаёт половину файла и ждёт разрешения продолжить.</summary>
    sealed class Release(byte[] manifest, byte[] exe) : HttpMessageHandler
    {
        public readonly TaskCompletionSource Continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Broken;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!.ToString();
            if (url.EndsWith("latest/download/release.json"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(manifest) });
            if (Broken || !url.EndsWith(".exe")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var content = new StreamContent(new Halves(exe, Continue.Task), 4096);
            content.Headers.ContentLength = exe.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }

        sealed class Halves(byte[] data, Task gate) : MemoryStream(data)
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
            {
                var half = Length / 2;
                // О ходе сообщается не чаще раза в 150 мс.
                if (Position == half) await Task.Delay(200, token);
                if (Position == half) return await base.ReadAsync(buffer[..1], token);
                if (Position < half) return await base.ReadAsync(buffer[..(int)Math.Min(half - Position, buffer.Length)], token);
                await gate.WaitAsync(token);
                return await base.ReadAsync(buffer, token);
            }
        }
    }

    [Fact]
    public Task Update_is_explained_at_every_step() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        box.Settings.App.DownloadUpdates = false;
        box.Settings.App.OfferInstall = false;
        box.SaveSettings();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var exe = File.ReadAllBytes(box.GameExe);
        var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(box.GameExe).FileVersion!;
        var manifest = ReleaseManifest.Sign(version, Convert.ToHexString(SHA256.HashData(exe)), key);
        var release = new Release(System.Text.Encoding.UTF8.GetBytes(manifest.ToJson()), exe) { Broken = true };
        var service = new UpdateService(box.Paths, Path.Combine(box.Root, "app", "SnowDepot.exe"), new Version(0, 0, 0, 1),
            new UpdateTransfer(new HttpClient(release), TimeSpan.FromSeconds(20), TimeSpan.Zero), Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
        var name = UpdateService.Display(Version.Parse(version));
        using var screen = new Screen(box, new UpdateController(service), []);

        await screen.Until(() => screen.Shows("Найдено обновление " + name), "находка");
        await screen.Until(() => screen.Shows("На сервере те же"), "главная");
        await UiThread.Shot(screen.Window, "update-found");
        await screen.Click("Что нового");
        Assert.EndsWith("/releases/tag/v" + name, screen.Opened.Single());
        await screen.Click("Скачать");
        await screen.Until(() => screen.Shows("не скачалось"), "ошибка");
        await UiThread.Shot(screen.Window, "update-failed");
        release.Broken = false;
        await screen.Click("Повторить");
        await screen.Until(() => screen.Shows("Скачиваю обновление " + name), "загрузка");
        await screen.Until(() => screen.Shows("50 % из"), "проценты");
        await UiThread.Shot(screen.Window, "update-progress");
        Assert.Null(screen.FindButton("Скачать"));
        release.Continue.SetResult();
        await screen.Until(() => screen.Shows($"Обновление {name} скачано"), "готово");
        await UiThread.Shot(screen.Window, "update-ready");
        Assert.NotNull(screen.FindButton("Обновить сейчас"));
        // Настоящая установка проверяется отдельно, здесь её запускать нельзя.
        await screen.Host.Updates.Check(UpdateChannel.Off, download: false);
    });
}
