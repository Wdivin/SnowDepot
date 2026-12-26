using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace SnowDepot.App;

/// <summary>Связывает рабочий поток логики с окном: сообщения уходят в журнал, вопросы — в диалоги.</summary>
sealed class WindowUi(Dispatcher dispatcher, Func<Window?> owner) : ILauncherUi
{
    public event Action<LogLevel, string>? Reported;
    public event Action<LauncherStep>? Progressed;

    public void Report(LogLevel level, string message) =>
        dispatcher.BeginInvoke(DispatcherPriority.Background, () => Reported?.Invoke(level, message));

    public void Progress(LauncherStep step) => dispatcher.BeginInvoke(() => Progressed?.Invoke(step));

    public bool AskPlayOffline(SnapshotInfo local) => Ask("Нет связи с сервером",
        "Можно играть с последними сейвами на этом компьютере. Они отправятся при следующем запуске с интернетом.\n" +
        "Если дело не в интернете, причина видна в журнале.",
        Pair(("Последний сейв здесь", local)), "Играть офлайн", "Отмена") == 0;

    public bool AskAcceptServer(SnapshotInfo server, SnapshotInfo local) => Ask("На сервере более новые сейвы",
        "Перед игрой они заменят сейвы на этом компьютере.",
        Pair(("На сервере", server), ("Здесь", local)), "Заменить и играть", "Отмена") == 0;

    public ConflictChoice AskConflict(SnapshotInfo server, SnapshotInfo offline) => Ask("Какие сейвы оставить?",
        "Здесь есть неотправленные сейвы, а на сервере за это время появились другие. " +
        "Второй вариант не пропадёт: он останется в «Отложенных».",
        Pair(("На сервере", server), ("Этот компьютер", offline)), "Оставить с сервера", "Оставить офлайн") switch
    {
        0 => ConflictChoice.Server,
        1 => ConflictChoice.Offline,
        // Закрытое окно — не выбор. Ничего ещё не заменено, вопрос повторится.
        _ => throw new LaunchCanceledException("Выбор сейвов отложен. Ничего не изменено, вопрос появится при следующем запуске."),
    };

    int Ask(string title, string message, Func<UIElement> content, params string[] buttons) =>
        dispatcher.Invoke(() => AppDialog.Ask(owner(), title, message, content(), buttons));

    internal static Func<UIElement> Pair(params (string Title, SnapshotInfo Info)[] items) => () =>
    {
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Margin = new Thickness(0, 16, 0, 0) };
        foreach (var (title, info) in items)
        {
            var panel = new StackPanel();
            panel.Children.Add(AppDialog.Styled("CardTitle", title));
            foreach (var line in Describe(info)) panel.Children.Add(AppDialog.Styled("Text", line));
            var card = new Border { Child = panel, Margin = new Thickness(0, 0, 8, 0) };
            card.SetResourceReference(FrameworkElement.StyleProperty, "Card");
            card.Margin = new Thickness(0, 0, 8, 0);
            grid.Children.Add(card);
        }
        return grid;
    };

    public static IEnumerable<string> Describe(SnapshotInfo info)
    {
        yield return info.Date;
        yield return info.Origin;
        if (info.Summary is not { } summary) yield break;
        yield return Progress(summary);
        if (summary.Place is { } place) yield return place;
    }

    /// <summary>Недавняя дата словами: «сегодня в 22:00». Остальные показываются как есть.</summary>
    public static string When(string date) => When(date, DateTime.Today);

    internal static string When(string date, DateTime today) =>
        !DateTime.TryParseExact(date, "dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? date
        : time.Date == today ? $"сегодня в {time:HH:mm}"
        : time.Date == today.AddDays(-1) ? $"вчера в {time:HH:mm}"
        : date;

    public static string Progress(SaveSummary summary) => $"Ранг {summary.Rank}, {summary.Money:N0} $";
}
