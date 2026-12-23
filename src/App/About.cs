using System.IO;
using System.Windows;

namespace SnowDepot.App;

/// <summary>Автор и условия. Текст лицензии хранится в самой программе: MIT требует прикладывать его к каждой копии.</summary>
static class About
{
    public const string Author = "Wdivin";
    public const string Project = "https://github.com/Wdivin/SnowDepot";

    public const string Terms =
        "Программа бесплатная и даётся «как есть», пользуешься на свой страх и риск. " +
        "Автор не отвечает за работу игры, потерю сейвов и другой ущерб. " +
        "Перед первой игрой сделай копию сейвов.";

    public const string Unofficial = "Неофициальный проект. SnowRunner и связанные с ним названия принадлежат их владельцам.";

    /// <summary>Программа одним файлом включает .NET, его уведомление тоже обязательно.</summary>
    const string Components = "В программу входит .NET: Copyright (c) .NET Foundation and Contributors, лицензия MIT с тем же текстом.";

    public static string ReadLicense()
    {
        using var stream = typeof(About).Assembly.GetManifestResourceStream("SnowDepot.License")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().ReplaceLineEndings("\n").Trim();
    }

    public static void ShowLicense(Window? owner)
    {
        // В файле строки короткие. В окне абзацы переносятся сами.
        var paragraphs = ReadLicense().Split("\n\n").Select(x => x.Replace('\n', ' '));
        var text = AppDialog.Styled("Text", string.Join("\n\n", paragraphs));
        text.Margin = new Thickness(0, 12, 0, 0);
        AppDialog.Ask(owner, "Лицензия", Components, text, "Закрыть");
    }
}
