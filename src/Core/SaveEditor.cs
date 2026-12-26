using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SnowDepot;

/// <summary>Числа сейва, которые можно изменить.</summary>
public sealed record SaveProgress(long Money, int Rank, long Experience);

/// <summary>
/// Меняет в файле CompleteSave деньги, ранг и опыт. Файл не пересобирается: заменяются только сами числа,
/// остальные байты прежние, поэтому незнакомые части формата не пострадают.
/// </summary>
public static class SaveEditor
{
    /// <summary>Больше игра на экране не показывает, а запас до предела её чисел остаётся.</summary>
    public const long Limit = 999_999_999;

    public const int MaxRank = 30;

    /// <summary>Сколько всего опыта нужно для ранга, начиная с первого. Числа из snowrunner-save-editor (MIT).</summary>
    static readonly int[] Thresholds =
    [
        0, 700, 1700, 2900, 4100, 5400, 6900, 8500, 10100, 11800, 13700, 15700, 17800, 20100, 22500,
        25000, 27500, 30100, 32700, 35500, 38300, 41300, 44300, 47500, 50700, 54100, 57500, 61100, 64900, 69000,
    ];

    /// <summary>Наименьший опыт этого ранга.</summary>
    public static long ExperienceOf(int rank) => Thresholds[Math.Clamp(rank, 1, MaxRank) - 1];

    public static int RankOf(long experience)
    {
        var rank = Array.FindLastIndex(Thresholds, x => x <= experience) + 1;
        return Math.Max(rank, 1);
    }

    /// <summary>Меняет самый свежий сейв папки: его карту, ранг и деньги видит игрок.</summary>
    internal static void Edit(string folder, SaveProgress shown, SaveProgress wanted)
    {
        (string File, SaveSummary Summary)? newest = null;
        foreach (var file in Directory.EnumerateFiles(folder).Where(x => SaveSummary.IsSaveSlot(Path.GetFileName(x))))
        {
            if (SaveSummary.TryParse(File.ReadAllText(file)) is { } summary &&
                (newest is null || SaveSummary.Newest(newest.Value.Summary, summary) == summary)) newest = (file, summary);
        }
        if (newest is not { } save) throw Unknown();
        File.WriteAllBytes(save.File, Apply(File.ReadAllBytes(save.File), shown, wanted));
    }

    /// <summary>Сейв с новыми числами. Если в файле не те числа, которые видел игрок, ничего не меняется.</summary>
    internal static byte[] Apply(byte[] save, SaveProgress shown, SaveProgress wanted)
    {
        if (wanted.Rank is < 1 or > MaxRank || Outside(wanted.Money, shown.Money) || Outside(wanted.Experience, shown.Experience))
            throw new LauncherException("Такие значения не подходят для сейва.");
        var fields = Find(save);
        if (Values(fields) != shown) throw new LauncherException("Сейвы успели измениться. Посмотри обновлённую историю и повтори.");

        using var result = new MemoryStream(save.Length + 32);
        var position = 0;
        foreach (var (name, field) in fields.OrderBy(x => x.Value.Start))
        {
            var value = name switch { "money" => wanted.Money, "rank" => wanted.Rank, _ => wanted.Experience };
            result.Write(save.AsSpan(position, field.Start - position));
            result.Write(Encoding.ASCII.GetBytes(value.ToString(CultureInfo.InvariantCulture)));
            position = field.Start + field.Length;
        }
        result.Write(save.AsSpan(position));
        var edited = result.ToArray();
        if (Values(Find(edited)) != wanted) throw new LauncherException("Проверка изменённого сейва не пройдена.");
        return edited;

        // Необычное прежнее значение можно оставить, но не ввести.
        static bool Outside(long value, long before) => value != before && (value < 0 || value > Limit);
    }

    readonly record struct Field(int Start, int Length, long Value);

    static SaveProgress Values(Dictionary<string, Field> fields) =>
        new(fields["money"].Value, (int)fields["rank"].Value, fields["experience"].Value);

    /// <summary>
    /// Места чисел внутри *.SslValue.persistentProfileData. Те же имена встречаются и в других частях файла,
    /// поэтому важен весь путь, а не только имя.
    /// </summary>
    static Dictionary<string, Field> Find(byte[] save)
    {
        var length = save.AsSpan().TrimEnd("\0 \r\n"u8).Length;
        var start = save.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
        var fields = new Dictionary<string, Field>();
        try
        {
            var reader = new Utf8JsonReader(save.AsSpan(start, length - start), new JsonReaderOptions { MaxDepth = 256 });
            var path = new string?[4];
            while (reader.Read())
            {
                // Свойства корня лежат на глубине 1.
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth is < 1 or > 4) continue;
                var name = reader.GetString();
                path[reader.CurrentDepth - 1] = name;
                if (reader.CurrentDepth != 4 || path[1] != "SslValue" || path[2] != "persistentProfileData" ||
                    name is not ("money" or "rank" or "experience")) continue;
                reader.Read();
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out var value) || reader.HasValueSequence ||
                    value != (int)value && name == "rank" ||
                    !fields.TryAdd(name, new(start + (int)reader.TokenStartIndex, reader.ValueSpan.Length, value)))
                    throw Unknown();
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { throw Unknown(ex); }
        return fields.Count == 3 ? fields : throw Unknown();
    }

    static LauncherException Unknown(Exception? inner = null) =>
        new("Формат этого сейва незнаком, менять его небезопасно.", inner);
}
