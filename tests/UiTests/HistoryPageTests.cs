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
        await screen.Until(() => screen.All<TabControl>().Any() && screen.All<TextBlock>().Any(x => x.Text == "Играется сейчас"), "список");
        await screen.Until(() => !screen.Shows("Проверяю сервер…"), "ответ сервера");
        SelectVariant(screen, tab, index);
    }

    static void SelectVariant(Screen screen, string tab, int index)
    {
        var tabs = screen.All<TabControl>().Single();
        tabs.SelectedItem = tabs.Items.Cast<TabItem>().Single(x => ((string)x.Header).StartsWith(tab));
        screen.Window.UpdateLayout();
        screen.All<TabControl>().Single();
        // Заголовки групп вариантами не считаются.
        var list = (ListBox)((DockPanel)((TabItem)tabs.SelectedItem).Content).Children[1];
        list.SelectedItem = list.Items.Cast<ListBoxItem>().Where(x => x.Tag is HistoryItem).ElementAt(index);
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
        using var screen = new Screen(box, "Выбрать");
        await OpenHistory(screen, "Снимки", 0);
        Assert.False(screen.FindButton("Играть с этого снимка…")!.IsEnabled);
        SelectVariant(screen, "Снимки", 2);
        await screen.Until(() => screen.Shows("Вашингтон, Бухта Солес") && screen.All<TextBlock>().All(x => x.Text != "…"), "подробности");
        await UiThread.Shot(screen.Window, "history");
        await screen.Click("Играть с этого снимка…");
        await screen.Until(() => screen.Shows("Следующая игра начнётся с сейвов от"), "возврат");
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
        using var screen = new Screen(box, "Отмена", "Изменить", "Отмена");
        await OpenHistory(screen, "Снимки", 0);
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

        // Кнопка ничего не загружает: пока не решено, с чего играть, правка закрыта.
        AddRealSave(box, "level_ru_08_02", 30);
        var head = box.Head;
        await screen.Until(() => screen.FindButton("Изменить деньги и опыт…") is { IsEnabled: true }, "подробности");
        await screen.Click("Проверить сервер");
        await screen.Until(() => screen.Shows("Правка закрыта: сначала реши"), "объяснение");
        Assert.False(screen.FindButton("Изменить деньги и опыт…")!.IsEnabled);
        Assert.Equal(head, box.Head);

        static T Find<T>(DependencyObject parent) => Descendants<T>(parent).First();
    });

    [Fact]
    public Task Server_state_is_visible_and_saves_are_synchronized() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        AddRealSave(box);
        using var screen = new Screen(box, "Отмена", "Загрузить", "Загрузить");
        await screen.Until(() => screen.Shows("На сервере 1 новый снимок"), "новые сейвы на сервере");
        await UiThread.Shot(screen.Window, "server-newer");
        // Отказ ничего не меняет.
        var head = box.Head;
        await screen.Click("Загрузить…");
        await screen.Until(() => screen.Dialogs.Count == 1, "вопрос");
        await ShotDialog(screen.Dialogs[0], "dialog-load");
        Assert.Equal(head, box.Head);
        await screen.Click("Загрузить…");
        await screen.Until(() => screen.Shows("На сервере те же сейвы") && screen.Shows("Вашингтон, Бухта Солес"), "загрузка");
        Assert.Null(screen.FindButton("Загрузить…"));
        await UiThread.Shot(screen.Window, "server-same");

        AddRealSave(box, "level_us_02_01", 28);
        AddRealSave(box, "level_ru_08_02", 30);
        head = box.Head;
        await OpenHistory(screen, "Снимки", 0);
        await screen.Until(() => screen.Shows("Белозерские Пашни, Институт") && screen.Shows("Аляска, Северный порт"), "снимки сервера");
        Assert.True(screen.Shows("Новые на сервере (2)"));
        Assert.Equal(2, screen.All<TextBlock>().Count(x => x.Text == "Только на сервере"));
        Assert.True(screen.FindButton("Играть с этого снимка…")!.IsEnabled);
        Assert.False(screen.FindButton("Изменить деньги и опыт…")!.IsEnabled);
        Assert.Equal(head, box.Head);
        await UiThread.Shot(screen.Window, "history-newer");
        await screen.Click("Загрузить…");
        await screen.Until(() => screen.Shows("Сейвы с сервера загружены") && screen.Shows("На сервере те же сейвы"), "загрузка");
        await screen.Until(() => screen.Shows("На этом компьютере и на сервере (4)"), "список");

        box.Disconnect();
        await screen.Click("Проверить сервер");
        await screen.Until(() => screen.Shows("Нет связи с сервером"), "нет связи");
        File.WriteAllText(box.RepoSave, "5");
        Sandbox.Git(box.Repo, "commit", "--quiet", "-am", "офлайн");
        box.Connect();
        screen.Host.Go("home");
        await OpenHistory(screen, "Снимки", 0);
        await screen.Until(() => screen.Shows("Ещё не отправлен 1 снимок") && screen.Shows("Не отправлены (1)"), "неотправленные");
        Assert.False(screen.FindButton("Изменить деньги и опыт…")!.IsEnabled);
        await UiThread.Shot(screen.Window, "history-unsent");
        await screen.Click("Отправить");
        await screen.Until(() => screen.Shows("Сейвы отправлены на сервер.") && screen.Shows("На сервере те же сейвы"), "отправка");
        Assert.Equal("5", box.ServerSave);
        await UiThread.Shot(screen.Window, "history-sent");
    });

    [Fact]
    public Task Snapshot_is_chosen_without_loading_the_newer_ones() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        box.Settings.History.Compact = false;
        box.SaveSettings();
        AddRealSave(box);
        box.Run("play");
        AddRealSave(box, "level_us_02_01", 28);
        AddRealSave(box, "level_ru_08_02", 30);
        using var screen = new Screen(box, "Отмена", "Выбрать", "Изменить", "Оставить с сервера");
        // Второй снимок сервера: не последний и не здешний.
        await OpenHistory(screen, "Снимки", 1);
        await screen.Until(() => screen.Shows("Аляска, Северный порт"), "подробности");
        var head = box.Head;
        await screen.Click("Играть с этого снимка…");
        await screen.Until(() => screen.Dialogs.Count == 1, "вопрос");
        Assert.Contains("останутся в истории", screen.Dialogs[0].Message);
        await ShotDialog(screen.Dialogs[0], "dialog-choose");
        Assert.Equal(head, box.Head);
        await screen.Click("Играть с этого снимка…");
        await screen.Until(() => screen.Shows("На сервере они тоже последние") && screen.Shows("На сервере те же сейвы"), "выбор");
        Assert.Contains("\"rank\":28", Sandbox.Git(box.Server, "show", "main:remote/CompleteSave.cfg"));

        // Без связи правка разрешена, но с предупреждением.
        box.Disconnect();
        await screen.Click("Проверить сервер");
        await screen.Until(() => screen.Shows("более новые сейвы могут быть на сервере"), "нет связи");
        await screen.Until(() => screen.FindButton("Изменить деньги и опыт…") is { IsEnabled: true }, "подробности");
        await UiThread.Shot(screen.Window, "history-offline");
        screen.Opening = dialog => Descend(dialog).OfType<TextBox>().First().Text = "777";
        await screen.Click("Изменить деньги и опыт…");
        await screen.Until(() => screen.Shows("Деньги и опыт изменены. Сейвы отправятся"), "правка");
        Assert.Contains("позже придётся выбрать", screen.Dialogs[2].Message);
        await ShotDialog(screen.Dialogs[2], "dialog-edit-offline");
        box.Connect();

        // Тем временем на другом компьютере тоже играли.
        AddRealSave(box, "level_us_16_01", 29);
        await screen.Click("Проверить сервер");
        await screen.Until(() => screen.Shows("Здесь и на сервере разные сейвы") && screen.Shows("Не отправлены (1)") && screen.Shows("Новые на сервере (1)"), "расхождение");
        Assert.False(screen.FindButton("Изменить деньги и опыт…")!.IsEnabled);
        await screen.Until(() => screen.All<TextBlock>().All(x => x.Text != "…"), "подробности");
        await UiThread.Shot(screen.Window, "history-diverged");
        await screen.Click("Выбрать…");
        await screen.Until(() => screen.Shows("Отложенные (1)") && screen.Shows("На сервере те же сейвы"), "выбор варианта");
        Assert.Contains("\"rank\":29", Sandbox.Git(box.Repo, "show", "HEAD:remote/CompleteSave.cfg"));

        static IEnumerable<DependencyObject> Descend(DependencyObject parent)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
            {
                yield return child;
                foreach (var deeper in Descend(child)) yield return deeper;
            }
        }
    });

    /// <summary>Те же страницы с вымышленными данными: снимки для README.</summary>
    [Fact]
    public Task Pictures_for_the_readme() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        box.Settings.Git.ComputerName = "ДОМ";
        (box.Settings.History.MaxSnapshots, box.Settings.History.MinSnapshots) = (30, 5);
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
        Assert.Equal(LauncherResult.Success, new Launcher(box.Paths, new SilentUi()).RenameProfile("main", "Андрей"));
        Assert.Equal(LauncherResult.Success, new Launcher(box.Paths, new SilentUi()).Separate());
        var older = new SaveHistory(box.Paths, LauncherConfig.Resolve(box.Settings, box.Paths)).Read().Where(x => x.Kind == HistoryKind.Snapshot).ToArray()[3];
        AddProfile("Маша", new ProfileSource.Saves(older), "2026-12-20T18:20:00");
        AddProfile("Хардкор", new ProfileSource.NewGame(true), "2026-12-22T20:00:00");
        Assert.Equal(LauncherResult.Success, new Launcher(box.Paths, new SilentUi()).SelectProfile("main"));

        void AddProfile(string name, ProfileSource source, string date)
        {
            Environment.SetEnvironmentVariable("GIT_COMMITTER_DATE", date);
            try { Assert.Equal(LauncherResult.Success, new Launcher(box.Paths, new SilentUi()).CreateProfile(name, source)); }
            finally { Environment.SetEnvironmentVariable("GIT_COMMITTER_DATE", null); }
        }

        using var screen = new Screen(box);
        await screen.Until(() => screen.Shows("На сервере те же сейвы"), "состояние сервера");
        await screen.Until(() => screen.Shows("Последние игры") && screen.Shows("$, ранг 23"), "последние игры");
        CheckNames(screen);
        await UiThread.Shot(screen.Window, "readme-home");
        await OpenProfiles(screen);
        CheckNames(screen);
        await UiThread.Shot(screen.Window, "readme-profiles");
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
        Assert.False(screen.FindButton("Играть с этого снимка…")!.IsEnabled);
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
