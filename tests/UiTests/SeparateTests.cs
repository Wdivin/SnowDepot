using System.Windows.Controls;
using SnowDepot.App;

namespace SnowDepot.Tests;

/// <summary>Перенос первого профиля из ветки main: предложение, вопрос и переключение другого компьютера.</summary>
public sealed partial class WindowTests
{
    [Fact]
    public Task First_profile_is_moved_from_main() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        AddRealSave(box);
        box.Run("play");
        var head = box.Head;
        using var screen = new Screen(box, "Отмена", "Перенести");
        await screen.Until(() => screen.Shows("Сейвы лежат в общей ветке main") && screen.Shows("На сервере те же сейвы"), "предложение");
        await UiThread.Shot(screen.Window, "separate-offer");
        await screen.Click("Перенести…");
        Assert.Equal(head, Sandbox.Git(box.Server, "rev-parse", "main"));
        await ShotDialog(screen.Dialogs[0], "dialog-separate");
        await screen.Click("Оставить так");
        await screen.Until(() => !screen.Shows("Сейвы лежат в общей ветке main"), "отказ");

        // Передумать можно в настройках. Ветку и имя сервера там больше не спрашивают.
        await screen.OpenSettings("Сервер");
        await screen.Until(() => screen.FindButton("Перенести из main…") is not null, "кнопка в настройках");
        Assert.False(screen.Shows("Ветка"));
        Assert.False(screen.Shows("Имя сервера в Git"));
        await UiThread.Shot(screen.Window, "tab-server-main");
        await screen.Click("Перенести из main…");
        await screen.Until(() => !screen.Host.Busy && screen.FindButton("Перенести из main…") is null, "перенос");
        Assert.Equal("README.md", Sandbox.Git(box.Server, "ls-tree", "-r", "--name-only", "main"));
        Assert.Equal(head, box.Head);

        screen.Host.Go("home");
        await screen.Until(() => screen.Shows("На сервере те же сейвы") && screen.Shows("Вашингтон, Бухта Солес"), "главная");
        await screen.Click("Играть");
        await screen.Until(() => !screen.Host.Busy && box.LocalSave == "2" && screen.Shows("На сервере те же сейвы"), "игра");
    });

    [Theory]
    [InlineData("home")]
    [InlineData("history")]
    [InlineData("profiles")]
    public Task Other_computer_switches_by_itself(string page) => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        AddRealSave(box);
        box.Run("play");
        // «Другой компьютер» переносит профиль, пока здесь всё по-старому.
        var other = new AppPaths(Path.Combine(box.Root, "Second"), Path.Combine(box.Root, "SecondPublic"));
        Directory.CreateDirectory(Path.GetDirectoryName(other.DefaultSharedSaves)!);
        box.Settings.Save(other.SettingsFile);
        new RepositorySetup(other, new SilentUi()).Clone(box.Server, LauncherConfig.Resolve(box.Settings, other));
        Assert.Equal(LauncherResult.Success, new Launcher(other, new SilentUi()).Separate());

        using var screen = new Screen(box);
        if (page != "home")
        {
            await screen.Until(() => !screen.Shows("Проверяю сервер…"), "главная");
            screen.Host.Go(page);
        }
        await screen.Until(() => !screen.Host.Busy && LauncherConfig.Resolve(box.Settings, box.Paths).Branch.StartsWith("profile/", StringComparison.Ordinal), "переключение");
        if (page == "profiles")
            await screen.Until(() => screen.All<ListBoxItem>().Count(x => x.Tag is ProfileInfo) == 1 && screen.Shows("Здесь и на сервере"), "список");
        else await screen.Until(() => screen.Shows("На сервере те же сейвы"), "состояние");
        Assert.False(screen.Shows("Сейвы лежат в общей ветке main"));
    });
}
