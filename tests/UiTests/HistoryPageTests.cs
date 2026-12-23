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
        await screen.Until(() => screen.Shows("Совпадают"), "главная");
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
