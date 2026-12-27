using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using SnowDepot.App;

namespace SnowDepot.Tests;

public sealed partial class WindowTests
{
    [Theory]
    [InlineData("26.12.2026 22:00", "сегодня в 22:00")]
    [InlineData("25.12.2026 00:05", "вчера в 00:05")]
    [InlineData("24.12.2026 23:59", "24.12.2026 23:59")]
    [InlineData("27.12.2026 01:00", "27.12.2026 01:00")]
    [InlineData("что-то другое", "что-то другое")]
    public void Recent_dates_are_words(string date, string expected) =>
        Assert.Equal(expected, WindowUi.When(date, new DateTime(2026, 12, 26)));

    [Theory]
    [InlineData(SnapshotKind.Game, 1900, 1, 0, "+900 $")]
    [InlineData(SnapshotKind.Game, 400, 2, 0, "−600 $, ранг 2")]
    [InlineData(SnapshotKind.Game, 1000, 2, 0, "ранг 2")]
    [InlineData(SnapshotKind.Game, 1000, 1, 70, "+70 опыта")]
    [InlineData(SnapshotKind.Game, 1000, 1, 0, "без изменений")]
    [InlineData(SnapshotKind.Edit, 9000, 1, 0, "изменено вручную")]
    [InlineData(SnapshotKind.Restore, 9000, 1, 0, "возврат к снимку")]
    [InlineData(SnapshotKind.Start, 9000, 1, 0, "начало профиля")]
    public void Result_of_a_game(SnapshotKind kind, long money, int rank, long experience, string expected)
    {
        var summary = new SaveSummary(money, rank, null, null) { Experience = experience };
        Assert.Equal(expected, HomePage.Result(new("", "", kind, summary, new(1000, 1, 0), false)).Text);
        if (kind == SnapshotKind.Game) Assert.Equal("", HomePage.Result(new("", "", kind, summary, null, false)).Text);
    }

    [Fact]
    public Task Recent_games_follow_the_profile() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        box.Settings.History.MaxSnapshots = 30;
        box.SaveSettings();
        AddRealSave(box);
        box.Run("play");
        using var screen = new Screen(box);
        await screen.Until(() => screen.Shows("Последние игры") && screen.Shows("Последняя копия сегодня в "), "последние игры");
        Assert.True(screen.Shows("Снимков: 3, сжатие при 30."));
        var play = screen.FindButton("Играть")!;
        Assert.Equal("Вашингтон, Бухта Солес", play.Tag);
        Assert.Equal("Вашингтон, Бухта Солес", AutomationProperties.GetHelpText(play));

        // Во время работы список остаётся на месте.
        File.WriteAllText(box.HoldFile, "");
        await screen.Click("Играть");
        await screen.Until(() => screen.Shows("Игра запущена"), "запуск игры");
        Assert.True(screen.Shows("Последние игры"));
        File.Delete(box.HoldFile);
        await screen.Until(() => screen.Shows("На сервере те же сейвы"), "конец игры");

        await screen.Click("Вся история");
        await screen.Until(() => screen.Window.CurrentPage is HistoryPage, "история");
        Assert.Equal("history", ((ListBoxItem)screen.All<ListBox>().First().SelectedItem).Tag);

        // У нового профиля игр ещё нет.
        Assert.Equal(LauncherResult.Success, new Launcher(box.Paths, new SilentUi()).CreateProfile("Маша", new ProfileSource.NewGame(true)));
        screen.Host.Go("home");
        await screen.Until(() => screen.FindButton("Играть: Маша") is not null && screen.Shows("Снимков: 1"), "новый профиль");
        Assert.False(screen.Shows("Последние игры"));
        Assert.Equal("Новая игра", screen.FindButton("Играть: Маша")!.Tag);
        await UiThread.Shot(screen.Window, "home-new");
    });

    [Theory]
    [InlineData(true, false, false, 0)]
    [InlineData(true, true, false, -2)]
    [InlineData(true, true, true, 4)]
    [InlineData(true, false, true, 4)]
    [InlineData(false, true, true, 0)]
    public void Raised_button_moves(bool moves, bool over, bool pressed, double expected) =>
        Assert.Equal(expected, RaisedButton.Target(moves, over, pressed).Offset);

    [Fact]
    public Task Buttons_look_clickable() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        AddRealSave(box);
        box.Run("play");
        using var screen = new Screen(box);
        await screen.Until(() => screen.Shows("Последние игры") && screen.Shows("На сервере те же сейвы"), "главная");
        Assert.All(screen.All<Button>(), x =>
        {
            var query = new QueryCursorEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.QueryCursorEvent };
            x.RaiseEvent(query);
            Assert.Equal(Cursors.Hand, query.Cursor);
            // Оформление Windows при этом остаётся прежним.
            Assert.Equal(14, x.FontSize);
        });
        Assert.All(screen.All<ListBox>().First().Items.Cast<ListBoxItem>(), x => Assert.Equal(Cursors.Hand, x.Cursor));

        var play = (RaisedButton)screen.FindButton("Играть")!;
        await UiThread.Shot(screen.Window, "play-rest");
        RaisedButton.Animated = () => true;
        try
        {
            var space = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(play)!, 0, Key.Space) { RoutedEvent = Keyboard.KeyDownEvent };
            play.RaiseEvent(space);
            await screen.Until(() => play.IsPressed && play.Offset == 4, "нажатие");
            await UiThread.Shot(screen.Window, "play-pressed");
            // Фокус ушёл до отпускания: кнопка поднимается, игра не запускается.
            play.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, play, null) { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
            await screen.Until(() => !play.IsPressed && play.Offset == 0, "отпускание");
        }
        finally { RaisedButton.Animated = () => SystemParameters.ClientAreaAnimation; }
        Assert.False(screen.Host.Busy);
        play.BeginAnimation(RaisedButton.OffsetProperty, null);
        play.BeginAnimation(RaisedButton.ZoomProperty, null);
        (play.Offset, play.Zoom) = (-2, 1.1);
        await UiThread.Shot(screen.Window, "play-over");
    });

    static readonly string Longest = new('Ш', 30);

    /// <summary>Самые длинные имя и карта, узкое окно: текст кнопки не выходит за её край.</summary>
    [Fact]
    public Task Play_button_fits_long_names() => UiThread.Run(async () =>
    {
        using var box = new Sandbox();
        AddRealSave(box, "level_us_10_02");
        box.Run("play");
        var launcher = new Launcher(box.Paths, new SilentUi());
        Assert.Equal(LauncherResult.Success, launcher.CreateProfile(Longest, new ProfileSource.Saves()));
        using var screen = new Screen(box);
        screen.Window.Width = screen.Window.MinWidth;
        await screen.Until(() => screen.FindButton("Играть: " + Longest) is not null && screen.Shows("На сервере те же сейвы"), "главная");
        screen.Window.UpdateLayout();
        await UiThread.Shot(screen.Window, "home-narrow");
        var play = screen.All<Button>().Single(x => x.Name == "PlayButton");
        foreach (var text in screen.All<TextBlock>().Where(x => x.IsDescendantOf(play)))
        {
            var right = text.TransformToAncestor(play).Transform(new(text.ActualWidth, 0)).X;
            Assert.True(right <= play.ActualWidth, $"{text.Text}: {right:0} из {play.ActualWidth:0}");
        }
    });
}
