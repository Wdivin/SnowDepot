using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace SnowDepot.App;

/// <summary>Строка «что с сейвами на сервере» с кнопками. Одинаковая на главной и в истории.</summary>
sealed class ServerBar : DockPanel
{
    readonly TextBlock mark = AppDialog.Styled("Text", "");
    readonly TextBlock title = AppDialog.Styled("Text", "");
    readonly TextBlock details = AppDialog.Styled("Secondary", "");
    readonly Button sync;
    readonly Button refresh;
    int request;

    /// <param name="sync">Загружает или отправляет сейвы.</param>
    /// <param name="refresh">Проверяет сервер снова.</param>
    public ServerBar(Action sync, Action refresh)
    {
        this.sync = FormParts.Command("", sync);
        this.refresh = FormParts.Command("Проверить сервер", refresh);
        mark.FontSize = 20;
        mark.FontWeight = title.FontWeight = FontWeights.SemiBold;
        mark.VerticalAlignment = VerticalAlignment.Center;
        mark.Margin = new Thickness(0, 0, 12, 0);
        AutomationProperties.SetLiveSetting(title, AutomationLiveSetting.Polite);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        this.sync.Margin = new Thickness(0, 0, 8, 0);
        buttons.Children.Add(this.sync);
        buttons.Children.Add(this.refresh);
        SetDock(buttons, Dock.Right);
        SetDock(mark, Dock.Left);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(title);
        text.Children.Add(details);
        Children.Add(buttons);
        Children.Add(mark);
        Children.Add(text);
        Show("", "Проверяю сервер…", "", null);
    }

    /// <summary>Спрашивает сервер и показывает ответ. null — ответ неизвестен или уже не нужен.</summary>
    public async Task<ServerState?> Check(LauncherConfig config)
    {
        var id = ++request;
        refresh.IsEnabled = false;
        Show("", "Проверяю сервер…", "", null);
        ServerState? state = null;
        string? error = null;
        try { state = await Task.Run(() => Overview.ReadServer(config)); }
        catch (Exception ex) when (AppHost.IsExpected(ex)) { error = ex.Message; }
        if (id != request) return state;
        refresh.IsEnabled = true;
        switch (state)
        {
            case ServerState.Synchronized:
                Show("✓", "На сервере те же сейвы", $"Всё отправлено, проверено в {DateTime.Now:HH:mm}.", null, "SystemFillColorSuccessBrush");
                break;
            case ServerState.Unsent:
                Show("↑", "Сейвы ещё не отправлены", "Они отправятся при следующей игре. Можно отправить сейчас.", "Отправить", "SystemFillColorCautionBrush");
                break;
            case ServerState.NewerOnServer:
                Show("↓", "На сервере есть более новые сейвы", "Они загрузятся перед игрой. Можно загрузить сейчас.", "Загрузить", "SystemFillColorCautionBrush");
                break;
            case ServerState.Unavailable:
                Show("!", "Нет связи с сервером", "Неизвестно, есть ли там более новые сейвы.", null, "SystemFillColorCautionBrush");
                break;
            default:
                Show("!", "Не удалось проверить сервер", error ?? "", null, "SystemFillColorCautionBrush");
                break;
        }
        return state;
    }

    /// <summary>Ответ на прежнюю проверку больше не нужен.</summary>
    public void Cancel() => request++;

    void Show(string sign, string text, string more, string? action, string? brush = null)
    {
        mark.Text = sign;
        mark.Visibility = sign.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (brush is not null) mark.SetResourceReference(TextBlock.ForegroundProperty, brush);
        title.Text = text;
        details.Text = more;
        details.Visibility = more.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        sync.Content = action;
        sync.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
    }
}
