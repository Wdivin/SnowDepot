using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SnowDepot;

/// <summary>Главное из файла CompleteSave: по этим данным игрок узнаёт своё сохранение.</summary>
public sealed partial record SaveSummary(long Money, int Rank, string? Level, DateTimeOffset? SavedAt)
{
    public long Experience { get; init; }

    public SaveProgress Progress => new(Money, Rank, Experience);

    // Коды и названия сверены с maprunner.info. Неизвестный регион показывается кодом.
    static readonly Dictionary<string, (string Region, string[] Maps)> Places = new(StringComparer.OrdinalIgnoreCase)
    {
        ["US_01"] = ("Мичиган", ["Блэк-Ривер", "Смитвиллская дамба", "Островное озеро", "Остров Драммонд"]),
        ["US_02"] = ("Аляска", ["Северный порт", "Горная река", "Белая долина", "Залив Педро"]),
        ["US_03"] = ("Висконсин", ["Блэк Бэджер Лейк", "Река Грэйнвудс"]),
        ["US_04"] = ("Юкон", ["Подтопленные Предгорья", "Пик Биг-Салмон"]),
        ["US_06"] = ("Мэн", ["Низина", "Национальный парк Йеллоурок"]),
        ["US_07"] = ("Теннесси", ["Горящая мельница"]),
        ["US_09"] = ("Онтарио", ["Река Олбани", "Сгоревший лес"]),
        ["US_10"] = ("Британская Колумбия", ["Дункан Бэй", "Национальный парк Норт-Пик"]),
        ["US_11"] = ("Скандинавия", ["Горная гряда", "Край озер"]),
        ["US_12"] = ("Северная Каролина", ["Залив Пайнлайн", "Реактивная зона", "Равнина", "Овиро Хиллз"]),
        ["US_14"] = ("Австрия", ["Унтерфельд", "Предгорье"]),
        ["US_15"] = ("Квебек", ["Гавань", "Озеро Рибьер"]),
        ["US_16"] = ("Вашингтон", ["Бухта Солес", "Нац. парк Селтен Ривер", "Горы Селтен Ривер"]),
        ["US_18"] = ("Чиапас", ["Коста Атардесер", "Сьерра Фуэрте"]),
        ["US_19"] = ("Швейцария", ["Грюнтальская низина", "Шнееталь", "Айсвандшпитце"]),
        ["RU_02"] = ("Таймыр", ["Карьер", "Болота", "Зимнегорск", "Овраг"]),
        ["RU_03"] = ("Кольский полуостров", ["Ковдозеро", "Имандра"]),
        ["RU_04"] = ("Амур", ["Река Урска", "Космодром", "Объект «Северный Щит»", "Чернокаменск"]),
        ["RU_05"] = ("Дон", ["Промзона", "Антоновский заповедник"]),
        ["RU_08"] = ("Белозерские Пашни", ["Перекресток", "Институт", "Основной район", "HarvestCorp"]),
        ["RU_13"] = ("Алматинская область", ["Жербайские Карьеры"]),
        ["RU_17"] = ("Зурдания", ["Зурданская долина", "Долина обвалов"]),
    };

    /// <summary>Регион и карта, например «Вашингтон, Бухта Солес».</summary>
    public string? Place
    {
        get
        {
            var match = MapCode().Match(Level ?? "");
            if (!match.Success) return null;
            var code = match.Groups[1].Value.ToUpperInvariant();
            if (!Places.TryGetValue(code, out var place)) return "Регион " + code;
            var map = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            return map >= 1 && map <= place.Maps.Length ? $"{place.Region}, {place.Maps[map - 1]}" : place.Region;
        }
    }

    public static bool IsSaveSlot(string fileName) => SlotName().IsMatch(fileName);

    /// <summary>Формат принадлежит игре и может измениться, поэтому ошибка чтения означает «нет данных».</summary>
    public static SaveSummary? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            using var document = JsonDocument.Parse(text.TrimEnd('\0', ' ', '\r', '\n'), new JsonDocumentOptions { MaxDepth = 256 });
            foreach (var root in document.RootElement.EnumerateObject())
            {
                if (root.Value.ValueKind != JsonValueKind.Object ||
                    !root.Value.TryGetProperty("SslValue", out var value) || value.ValueKind != JsonValueKind.Object ||
                    !value.TryGetProperty("persistentProfileData", out var profile) || profile.ValueKind != JsonValueKind.Object)
                    continue;
                var level = value.TryGetProperty("lastLoadedLevel", out var map) && map.ValueKind == JsonValueKind.String
                    ? map.GetString()
                    : null;
                return new SaveSummary(Number(profile, "money"), (int)Number(profile, "rank"), level, Time(value)) { Experience = Number(profile, "experience") };
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { /* Данных не будет. */ }
        return null;
    }

    public static SaveSummary? Newest(SaveSummary? a, SaveSummary? b)
    {
        if (a is null || b is null) return a ?? b;
        return (b.SavedAt ?? DateTimeOffset.MinValue) > (a.SavedAt ?? DateTimeOffset.MinValue) ? b : a;
    }

    static long Number(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) &&
        number is >= int.MinValue and <= 1e15
            ? (long)number
            : 0;

    static DateTimeOffset? Time(JsonElement value)
    {
        if (!value.TryGetProperty("saveTime", out var time) || time.ValueKind != JsonValueKind.Object ||
            !time.TryGetProperty("timestamp", out var stamp) || stamp.ValueKind != JsonValueKind.String)
            return null;
        var text = stamp.GetString()!;
        if (!text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
            !long.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var milliseconds) ||
            milliseconds is <= 0 or > 253402300799999)
            return null;
        return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).ToLocalTime();
    }

    [GeneratedRegex(@"^level_((?:us|ru)_\d\d)_(\d\d)", RegexOptions.IgnoreCase)]
    private static partial Regex MapCode();

    [GeneratedRegex(@"^completesave\d*\.(cfg|dat)$", RegexOptions.IgnoreCase)]
    private static partial Regex SlotName();
}
