using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace SnowDepot.App;

/// <summary>Поля «Деньги», «Ранг» и «Опыт» для диалога. Ранг и опыт подстраиваются друг под друга.</summary>
sealed class ProgressEditor : StackPanel, IDialogInput
{
    readonly SaveProgress shown;
    readonly TextBox money;
    readonly ComboBox rank;
    readonly TextBox experience;
    readonly TextBlock hint = AppDialog.Styled("Secondary", "");
    bool linking;

    public ProgressEditor(SaveProgress shown)
    {
        this.shown = shown;
        Margin = new Thickness(0, 12, 0, 0);
        money = FormParts.Field(this, "Деньги", $"Сейчас {shown.Money:N0}", new TextBox { Text = Plain(shown.Money) });
        rank = FormParts.Field(this, "Ранг", $"Сейчас {shown.Rank}", new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
        foreach (var value in Enumerable.Range(1, SaveEditor.MaxRank)) rank.Items.Add(value);
        rank.SelectedItem = shown.Rank;
        experience = FormParts.Field(this, "Опыт", $"Сейчас {shown.Experience:N0}", new TextBox { Text = Plain(shown.Experience) });
        AutomationProperties.SetLiveSetting(hint, AutomationLiveSetting.Polite);
        hint.Margin = new Thickness(0, 8, 0, 0);
        Children.Add(hint);

        money.TextChanged += (_, _) => Update();
        rank.SelectionChanged += (_, _) => Link(() =>
        {
            // Опыт прежнего ранга возвращается целиком, чтобы случайный выбор ничего не отнял.
            if (rank.SelectedItem is int value)
                experience.Text = Plain(value == shown.Rank ? shown.Experience : SaveEditor.ExperienceOf(value));
        });
        experience.TextChanged += (_, _) => Link(() =>
        {
            if (Number(experience.Text) is { } value)
                rank.SelectedItem = value == shown.Experience ? shown.Rank : SaveEditor.RankOf(value);
        });
        Update();
    }

    /// <summary>Новые значения или null, если они неверны.</summary>
    public SaveProgress? Value => Read(money, shown.Money) is { } m && Read(experience, shown.Experience) is { } e && rank.SelectedItem is int r
        ? new(m, r, e)
        : null;

    public bool Ready => Value is { } value && value != shown;
    public event Action? ReadyChanged;

    void Link(Action change)
    {
        if (linking) return;
        linking = true;
        try { change(); }
        finally { linking = false; }
        Update();
    }

    void Update()
    {
        hint.Text = Value is null
            ? $"Деньги и опыт — целые числа от 0 до {SaveEditor.Limit:N0}."
            : "Опыт меняется вместе с рангом. Для каждого ранга подставляется наименьший опыт, его можно увеличить.";
        ReadyChanged?.Invoke();
    }

    static string Plain(long value) => value.ToString(CultureInfo.InvariantCulture);

    static long? Read(TextBox box, long before) =>
        Number(box.Text) is { } value && (value == before || value is >= 0 and <= SaveEditor.Limit) ? value : null;

    /// <summary>Пробелы между разрядами допустимы: число могли скопировать из окна.</summary>
    static long? Number(string text) =>
        long.TryParse(string.Concat(text.Where(x => !char.IsWhiteSpace(x))), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
}
