using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace SnowDepot.App;

/// <summary>Одинаковые строки «подпись слева, поле справа» для настроек и мастера.</summary>
static class FormParts
{
    const double LabelWidth = 250;

    public static StackPanel Card(Panel parent, string? title = null)
    {
        var panel = new StackPanel();
        if (title is not null) panel.Children.Add(AppDialog.Styled("CardTitle", title));
        var card = new Border { Child = panel };
        card.SetResourceReference(FrameworkElement.StyleProperty, "Card");
        parent.Children.Add(card);
        return panel;
    }

    public static T Field<T>(Panel card, string title, string? hint, T control, params Button[] buttons) where T : FrameworkElement
    {
        var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        label.Children.Add(AppDialog.Styled("Text", title));
        if (hint is not null) label.Children.Add(AppDialog.Styled("Secondary", hint));
        AutomationProperties.SetName(control, title);

        var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(control);
        if (buttons.Length > 0)
        {
            foreach (var button in buttons) AutomationProperties.SetName(button, $"{title}: {button.Content}");
            var row = Row(buttons);
            row.Margin = new Thickness(0, 8, 0, 0);
            right.Children.Add(row);
        }
        Grid.SetColumn(right, 1);
        card.Children.Add(new Grid
        {
            Margin = new Thickness(0, 4, 0, 4),
            ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(LabelWidth) }, new ColumnDefinition() },
            Children = { label, right },
        });
        return control;
    }

    public static WrapPanel Row(params UIElement[] items)
    {
        var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var item in items)
        {
            if (item is FrameworkElement element) element.Margin = new Thickness(0, 0, 8, 6);
            row.Children.Add(item);
        }
        return row;
    }

    public static Button Command(string text, Action action, bool accent = false)
    {
        var button = new Button { Content = text };
        if (accent) button.SetResourceReference(FrameworkElement.StyleProperty, "AccentButtonStyle");
        button.Click += (_, _) => action();
        return button;
    }
}
