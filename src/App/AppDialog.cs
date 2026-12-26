using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace SnowDepot.App;

/// <summary>Содержимое диалога, которое решает, можно ли нажать главную кнопку.</summary>
interface IDialogInput
{
    bool Ready { get; }
    event Action? ReadyChanged;
}

/// <summary>Единый вид вопросов и сообщений. Возвращает номер кнопки или -1, если окно закрыли.</summary>
sealed class AppDialog : Window
{
    /// <summary>Замена показа в тестах: получает готовое окно и возвращает номер кнопки.</summary>
    internal static Func<AppDialog, int>? Override;

    int result = -1;

    internal string Message { get; }
    internal IReadOnlyList<Button> Choices { get; }

    AppDialog(Window? owner, string title, string message, UIElement? content, string[] buttons)
    {
        Title = title;
        Message = message;
        Width = content is null ? 460 : 620;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 700;
        ResizeMode = ResizeMode.NoResize;
        var visible = owner is { IsVisible: true };
        ShowInTaskbar = !visible;
        WindowStartupLocation = !visible ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        if (visible) Owner = owner;
        SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorQuarternaryBrush");

        var text = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        text.Children.Add(Styled("CardTitle", title));
        text.Children.Add(Styled("Text", message));
        if (content is not null) text.Children.Add(content);

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(24, 0, 24, 20) };
        var choices = new List<Button>();
        for (var i = 0; i < buttons.Length; i++)
        {
            var index = i;
            var button = new Button { Content = buttons[i], MinWidth = 96, Margin = new Thickness(8, 0, 0, 0) };
            if (i == 0)
            {
                button.SetResourceReference(StyleProperty, "AccentButtonStyle");
                button.IsDefault = true;
            }
            button.Click += (_, _) => { result = index; Close(); };
            choices.Add(button);
            row.Children.Add(button);
        }
        Choices = choices;
        if (content is IDialogInput input)
        {
            choices[0].IsEnabled = input.Ready;
            input.ReadyChanged += () => choices[0].IsEnabled = input.Ready;
        }

        var layout = new DockPanel();
        DockPanel.SetDock(row, Dock.Bottom);
        layout.Children.Add(row);
        layout.Children.Add(new ScrollViewer { Content = text, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false });
        Content = layout;
        AutomationProperties.SetHelpText(this, message);
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    public static int Ask(Window? owner, string title, string message, UIElement? content, params string[] buttons)
    {
        var dialog = new AppDialog(owner, title, message, content, buttons);
        if (Override is not null) return Override(dialog);
        dialog.ShowDialog();
        return dialog.result;
    }

    public static void Tell(Window? owner, string title, string message) => Ask(owner, title, message, null, "Понятно");

    internal static TextBlock Styled(string style, string text)
    {
        var block = new TextBlock { Text = text };
        block.SetResourceReference(StyleProperty, style);
        return block;
    }
}
