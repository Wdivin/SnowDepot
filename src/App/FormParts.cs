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

    /// <summary>Два коротких поля в одной строке.</summary>
    /// <param name="card">Куда добавить.</param>
    /// <param name="title">Подпись первого поля.</param>
    /// <param name="between">Подпись второго, продолжает фразу.</param>
    /// <param name="name">Полное имя второго поля для экранного диктора.</param>
    public static (TextBox First, TextBox Second) Pair(Panel card, string title, string between, string name)
    {
        var second = new TextBox { Width = 70 };
        AutomationProperties.SetName(second, name);
        var first = new TextBox { Width = 70 };
        var line = new WrapPanel();
        Field(card, title, null, line);
        AutomationProperties.SetName(line, "");
        AutomationProperties.SetName(first, title);
        var text = AppDialog.Styled("Text", between);
        text.VerticalAlignment = VerticalAlignment.Center;
        text.Margin = new Thickness(12, 0, 12, 0);
        line.Children.Add(first);
        line.Children.Add(text);
        line.Children.Add(second);
        return (first, second);
    }

    /// <summary>Список со скруглёнными строками во всю ширину.</summary>
    public static ListBox List()
    {
        var list = new ListBox();
        list.SetResourceReference(FrameworkElement.StyleProperty, "RowList");
        return list;
    }

    /// <summary>Короткая отметка на цветном фоне.</summary>
    public static Border Badge(string text, string color, string background)
    {
        var label = AppDialog.Styled("Secondary", text);
        label.SetResourceReference(TextBlock.ForegroundProperty, color);
        var tag = new Border { Child = label, CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 1, 8, 2), VerticalAlignment = VerticalAlignment.Center };
        tag.SetResourceReference(Border.BackgroundProperty, background);
        return tag;
    }

    /// <summary>Кружок с первой буквой имени профиля.</summary>
    public static Border Avatar(string name, bool accent)
    {
        var letter = AppDialog.Styled("Text", System.Globalization.StringInfo.GetNextTextElement(name).ToUpperInvariant());
        letter.FontWeight = FontWeights.SemiBold;
        letter.HorizontalAlignment = HorizontalAlignment.Center;
        letter.VerticalAlignment = VerticalAlignment.Center;
        letter.SetResourceReference(TextBlock.ForegroundProperty, accent ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorPrimaryBrush");
        var circle = new Border { Child = letter, Width = 36, Height = 36, CornerRadius = new CornerRadius(18), VerticalAlignment = VerticalAlignment.Center };
        circle.SetResourceReference(Border.BackgroundProperty, accent ? "AccentFillColorDefaultBrush" : "ControlFillColorDefaultBrush");
        if (!accent)
        {
            circle.BorderThickness = new Thickness(1);
            circle.SetResourceReference(Border.BorderBrushProperty, "ControlStrongStrokeColorDefaultBrush");
        }
        return circle;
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
