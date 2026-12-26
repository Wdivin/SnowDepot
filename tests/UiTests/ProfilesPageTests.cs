using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SnowDepot.App;

namespace SnowDepot.Tests;

/// <summary>Страница «Профили» и её следы на остальных страницах.</summary>
public sealed partial class WindowTests
{
    static async Task OpenProfiles(Screen screen)
    {
        screen.Host.Go("profiles");
        await screen.Until(() => screen.All<ListBoxItem>().Any(x => x.Tag is ProfileInfo) && !screen.Shows("Проверяю сервер…"), "профили");
    }

    static void SelectProfile(Screen screen, string name) =>
        screen.All<ListBoxItem>().Single(x => x.Tag is ProfileInfo profile && profile.Name == name).IsSelected = true;

    static IEnumerable<T> Descendants<T>(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            if (child is T found) yield return found;
            foreach (var deeper in Descendants<T>(child)) yield return deeper;
        }
    }

    static TextBox NameBox(AppDialog dialog) => Descendants<TextBox>(dialog).First(x => AutomationProperties.GetName(x) == "Имя");

    [Fact]
    public Task Profiles_are_created_selected_and_deleted() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        AddRealSave(box);
        box.Run("play");
        using var screen = new Screen(box, "Создать", "Отмена", "Удалить", "Понятно");
        await screen.Until(() => screen.Shows("На сервере те же сейвы"), "главная");
        Assert.NotNull(screen.FindButton("Играть"));
        Assert.True(screen.Shows("Основной"));
        await screen.Click("Профили…");
        await OpenProfiles(screen);
        Assert.False(screen.FindButton("Выбрать")!.IsEnabled);
        Assert.False(screen.FindButton("Удалить…")!.IsEnabled);
        Assert.True(screen.Shows("Этот профиль лежит в ветке main"));

        screen.Opening = dialog =>
        {
            Assert.False(dialog.Choices[0].IsEnabled);
            NameBox(dialog).Text = "основной";
            Assert.False(dialog.Choices[0].IsEnabled);
            Assert.Contains(Descendants<TextBlock>(dialog), x => x.Text == "Такой профиль уже есть.");
            NameBox(dialog).Text = "С_нуля";
            Assert.True(dialog.Choices[0].IsEnabled);
            // Без папки выбрать «из папки» нельзя.
            var options = Descendants<RadioButton>(dialog).ToArray();
            options[2].IsChecked = true;
            Assert.False(dialog.Choices[0].IsEnabled);
            options[0].IsChecked = true;
            Assert.True(dialog.Choices[0].IsEnabled);
        };
        await screen.Click("Новый профиль…");
        await screen.Until(() => screen.Shows("Новая игра") && screen.Shows("На сервере те же сейвы"), "новый профиль на главной");
        await ShotDialog(screen.Dialogs[0], "dialog-profile");
        Assert.NotNull(screen.FindButton("Играть: С_нуля"));
        await UiThread.Shot(screen.Window, "home-profile");
        await screen.Click("Играть: С_нуля");
        await screen.Until(() => !screen.Host.Busy && box.LocalSave == "1" && screen.Shows("На сервере те же сейвы"), "игра");

        await screen.Click("Сменить…");
        await OpenProfiles(screen);
        Assert.True(screen.Shows("сначала выбери другой"));
        SelectProfile(screen, "Основной");
        await screen.Click("Выбрать");
        await screen.Until(() => screen.Shows("Вашингтон, Бухта Солес") && screen.FindButton("Играть: Основной") is not null, "смена");

        await OpenProfiles(screen);
        await UiThread.Shot(screen.Window, "profiles");
        SelectProfile(screen, "С_нуля");
        await screen.Click("Удалить…");
        await OpenProfiles(screen);
        SelectProfile(screen, "С_нуля");
        await screen.Click("Удалить…");
        await screen.Until(() => screen.Shows("Профиль «С_нуля» удалён") && screen.All<ListBoxItem>().Count(x => x.Tag is ProfileInfo) == 1, "удаление");
        await ShotDialog(screen.Dialogs[1], "dialog-profile-delete");
        Assert.DoesNotContain("profile/", Sandbox.Git(box.Server, "for-each-ref"));
    });

    [Fact]
    public Task Profile_is_created_from_history_and_renamed() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        box.Settings.History.Compact = false;
        box.Settings.App.AskProfile = true;
        box.SaveSettings();
        AddRealSave(box);
        box.Run("play");
        AddRealSave(box, "level_ru_08_02", 30);
        box.Run("play");
        using (var screen = new Screen(box, "Создать", "Переименовать"))
        {
            // Профиль один, поэтому спрашивать не о чем.
            Assert.IsType<HomePage>(screen.Window.CurrentPage);
            await OpenHistory(screen, "Снимки", 2);
            screen.Opening = dialog => NameBox(dialog).Text = "Маша";
            await screen.Click("Новый профиль отсюда…");
            await screen.Until(() => screen.FindButton("Играть: Маша") is not null && screen.Shows("Вашингтон, Бухта Солес"), "профиль из снимка");
            await ShotDialog(screen.Dialogs[0], "dialog-profile-history");
            await OpenHistory(screen, "Снимки", 0);
            Assert.True(screen.Shows("История: Маша"));
            Assert.True(screen.Shows("начало профиля"));

            await OpenProfiles(screen);
            screen.Opening = dialog =>
            {
                Assert.Equal("Маша", NameBox(dialog).Text);
                Assert.False(dialog.Choices[0].IsEnabled);
                NameBox(dialog).Text = "Мария";
            };
            await screen.Click("Переименовать…");
            await screen.Until(() => screen.Shows("Мария") && screen.Shows("Профиль переименован"), "новое имя");

            // Без связи сменить профиль можно, остальное закрыто.
            box.Disconnect();
            screen.Host.Go("home");
            await OpenProfiles(screen);
            await screen.Until(() => screen.Shows("можно только выбрать профиль"), "нет связи");
            Assert.False(screen.FindButton("Новый профиль…")!.IsEnabled);
            SelectProfile(screen, "Основной");
            Assert.True(screen.FindButton("Выбрать")!.IsEnabled);
            await UiThread.Shot(screen.Window, "profiles-offline");
            box.Connect();
        }
        using (var screen = new Screen(box)) Assert.IsType<ProfilesPage>(screen.Window.CurrentPage);
    });

    [Fact]
    public Task Removed_profile_can_be_returned() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        AddRealSave(box);
        box.Run("play");
        Assert.Equal(LauncherResult.Success, new Launcher(box.Paths, new SilentUi()).CreateProfile("Гость", new ProfileSource.Saves()));
        var id = LauncherConfig.Resolve(box.Settings, box.Paths).ProfileId;
        Sandbox.Git(box.Server, "update-ref", "-d", "refs/heads/profile/" + id);
        using var screen = new Screen(box);
        await screen.Until(() => screen.Shows("Профиля на сервере больше нет"), "объяснение");
        await UiThread.Shot(screen.Window, "home-removed");
        await OpenHistory(screen, "Снимки", 0);
        Assert.True(screen.Shows("Верни его кнопкой"));
        Assert.False(screen.FindButton("Играть с этого снимка…")!.IsEnabled);
        await screen.Click("Вернуть на сервер");
        await screen.Until(() => screen.Shows("На сервере те же сейвы"), "возврат");
        Assert.Contains("profile/" + id, Sandbox.Git(box.Server, "for-each-ref"));
        await OpenProfiles(screen);
        Assert.True(screen.Shows("Гость"));
    });
}
