using System.Windows.Controls;
using System.Windows.Automation;
using SnowDepot.App;

namespace SnowDepot.Tests;

/// <summary>Вкладка «История» в настройках: правила сжатия по профилям.</summary>
public sealed partial class WindowTests
{
    const string MaxField = "Сжимать, когда снимков станет";
    const string MinField = "Сколько последних оставлять";

    static ComboBox ProfileBox(Screen screen) => screen.All<ComboBox>().Single(x => AutomationProperties.GetName(x) == "Профиль");

    static void Pick(Screen screen, string name) => ProfileBox(screen).SelectedItem = name;

    static IReadOnlyDictionary<string, SnapshotLimits?> Limits(Sandbox box) => ProfileList.ReadLimits(
        LauncherConfig.Resolve(Settings.Load(box.Paths.SettingsFile), box.Paths), box.Paths, refresh: true).ToDictionary(x => x.Name, x => x.Limits);

    [Fact]
    public Task Compaction_rules_are_shared_per_profile() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        Assert.Equal(LauncherResult.Success, new Launcher(box.Paths, new SilentUi()).CreateProfile("Маша", new ProfileSource.Saves()));
        using var screen = new Screen(box, "Не сохранять");
        await screen.OpenSettings("История");
        await screen.Until(() => screen.Shows("Пока не общие") && ProfileBox(screen).Items.Count == 2, "профили");
        Assert.Equal(("Маша", "3", "1"), (ProfileBox(screen).SelectedItem, screen.Field(MaxField).Text, screen.Field(MinField).Text));
        await UiThread.Shot(screen.Window, "tab-history-own");

        // Правки разных профилей живут рядом и сохраняются вместе.
        screen.Field(MaxField).Text = "30";
        screen.Field(MinField).Text = "5";
        Pick(screen, "Основной");
        Assert.Equal("3", screen.Field(MaxField).Text);
        screen.Field(MaxField).Text = "много";
        Pick(screen, "Маша");
        Assert.Equal("30", screen.Field(MaxField).Text);
        Assert.False(await screen.Settings.Save());
        Assert.Equal(("Основной", "много"), (ProfileBox(screen).SelectedItem, screen.Field(MaxField).Text));
        screen.Field(MaxField).Text = "12";
        await screen.Click("Сохранить");
        await screen.Until(() => !screen.Host.Busy && !screen.Settings.Dirty, "сохранение");
        await screen.Until(() => screen.Shows("Общие для всех компьютеров"), "подпись");
        Assert.Equal((new(true, 30, 5), new(true, 12, 1)), (Limits(box)["Маша"]!, Limits(box)["Основной"]!));
        await UiThread.Shot(screen.Window, "tab-history-shared");
        var tab = screen.All<ScrollViewer>().First(x => x.Content is StackPanel);
        Assert.Equal(0, tab.ScrollableHeight);

        // То же для всех профилей сразу. Отказ возвращает прежнее.
        Pick(screen, "Маша");
        await screen.Click("Применить ко всем профилям");
        Assert.True(screen.Settings.Dirty);
        Assert.False(screen.FindButton("Применить ко всем профилям")!.IsEnabled);
        await screen.Click("Отменить изменения");
        Assert.False(screen.Settings.Dirty);
        await screen.Click("Применить ко всем профилям");
        await screen.Click("Сохранить");
        await screen.Until(() => !screen.Host.Busy && !screen.Settings.Dirty, "сохранение для всех");
        Assert.All(Limits(box).Values, x => Assert.Equal(new(true, 30, 5), x));

        // Без сжатия числа не нужны.
        var compact = screen.All<CheckBox>().Single(x => ((string)x.Content).StartsWith("Сжимать историю"));
        compact.IsChecked = false;
        compact.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.False(screen.Field(MaxField).IsEnabled);

        // Без связи введённое не теряется.
        box.Disconnect();
        Assert.False(await screen.Settings.Save());
        Assert.True(screen.Shows("Настройки снимков не сохранены. Нет связи") && screen.Settings.Dirty);
        box.Connect();
        screen.Host.Go("home");
        Assert.IsType<HomePage>(screen.Window.CurrentPage);
        await screen.OpenSettings("История");
        await screen.Until(() => screen.Shows("Общие для всех компьютеров, у"), "снова общие");
        screen.Field(MinField).Text = "6";
        // Запись на сервер завершается на самой странице, после неё открывается та, которую выбрали.
        screen.Answer("Сохранить");
        screen.Host.Go("profiles");
        Assert.IsType<SettingsPage>(screen.Window.CurrentPage);
        await screen.Until(() => screen.Window.CurrentPage is ProfilesPage && !screen.Host.Busy, "переход после сохранения");
        Assert.Equal(6, Limits(box)["Маша"]!.Min);
    });

    /// <summary>Карточка на главной прячется на время работы и должна вернуться, где бы работа ни началась.</summary>
    [Fact]
    public Task Home_is_complete_after_leaving_during_work() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        using var screen = new Screen(box);
        await screen.OpenSettings("Сервис");
        await screen.Click("Проверить настройки");
        screen.Answer("Понятно");
        Assert.True(screen.Host.Busy);
        screen.Host.Go("home");
        await screen.Until(() => screen.Dialogs.Count == 1, "проверка");
        await screen.Until(() => screen.Shows("Сохранено ") && screen.Shows("На сервере те же сейвы"), "карточка");

        // Уйти, пока настройки записываются на сервер, можно без повторного вопроса.
        await screen.OpenSettings("История");
        await screen.Click("Сделать общими");
        await screen.Click("Сохранить");
        Assert.True(screen.Host.Busy);
        screen.Host.Go("home");
        await screen.Until(() => screen.Window.CurrentPage is HomePage, "переход");
        await screen.Until(() => screen.Shows("Сохранено ") && screen.Shows("На сервере те же сейвы"), "карточка после сохранения");
        Assert.NotNull(Limits(box)["Основной"]);
    });

    [Fact]
    public Task Single_profile_can_share_its_numbers_unchanged() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        using var screen = new Screen(box);
        await screen.OpenSettings("История");
        await screen.Click("Сделать общими");
        Assert.True(screen.Settings.Dirty);
        await screen.Click("Сохранить");
        await screen.Until(() => !screen.Host.Busy && screen.Shows("Общие для всех компьютеров, у"), "общие");
        Assert.Null(screen.FindButton("Сделать общими"));
        Assert.Equal(new(true, 3, 1), Limits(box)["Основной"]);
    });

    [Fact]
    public Task Rules_without_a_server_stay_here() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        MakeLocal(box);
        using var screen = new Screen(box);
        await screen.OpenSettings("История");
        await screen.Until(() => screen.Shows("У каждого профиля свои."), "вкладка");
        Assert.Null(screen.FindButton("Сделать общими"));
        screen.Field(MaxField).Text = "20";
        await screen.Click("Сохранить");
        await screen.Until(() => !screen.Host.Busy && !screen.Settings.Dirty, "сохранение");
        Assert.Equal(20, Limits(box)["Основной"]!.Max);
        await UiThread.Shot(screen.Window, "tab-history-local");
    });
}
