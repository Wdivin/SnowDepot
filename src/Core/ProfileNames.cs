using System.Text.Json;
using System.Text.Json.Serialization;

namespace SnowDepot;

/// <summary>Когда и до скольких снимков сжимать историю профиля.</summary>
/// <param name="Compact">Сжимать ли вообще.</param>
/// <param name="Max">Сжимать, когда снимков станет столько.</param>
/// <param name="Min">Сколько последних оставлять.</param>
public sealed record SnapshotLimits(bool Compact, int Max, int Min)
{
    [JsonIgnore] public bool IsValid => Min >= 1 && Max > Min;

    public void Check()
    {
        if (Min < 1 || Max < 1) throw new LauncherException("Число снимков должно быть не меньше 1.");
        if (Max <= Min) throw new LauncherException("Сжимать нужно при большем числе снимков, чем остаётся.");
    }
}

/// <summary>
/// Имена профилей. Лежат на сервере в отдельной ветке, поэтому одинаковы на всех компьютерах, а переименование
/// не добавляет снимков в историю сейвов. Последний прочитанный ответ хранится рядом с настройками.
/// </summary>
public sealed class ProfileNames
{
    public const string Branch = "snowdepot/profiles";
    public const string FileName = "profiles.json";
    public const string MainName = "Основной";
    public const int MaxLength = 30;
    const int CurrentSchema = 1;

    /// <summary>Первый профиль лежит не в main. Версии, которые этого не знают, менять такую запись не должны.</summary>
    const int SeparateSchema = 2;

    public int SchemaVersion { get; set; } = CurrentSchema;

    /// <summary>Номер, который первый профиль получил при переходе из main в свою ветку. null — он ещё в main.</summary>
    public string? First { get; set; }

    /// <summary>Номер профиля и его имя.</summary>
    public Dictionary<string, string> Names { get; set; } = [];

    /// <summary>
    /// Общие для всех компьютеров правила сжатия, по номеру профиля. У кого их нет, тот живёт по настройкам компьютера.
    /// Версии до 1.4 этого раздела не знают, но при записи имён сохраняют.
    /// </summary>
    public Dictionary<string, SnapshotLimits>? Limits { get; set; }

    [JsonExtensionData] public Dictionary<string, JsonElement>? Other { get; set; }

    /// <summary>Ответ сервера, запомненный на этом компьютере.</summary>
    sealed class Cache
    {
        public string Address { get; set; } = "";
        public string? Head { get; set; }
        public ProfileNames Server { get; set; } = new();

        /// <summary>Имена, которых на сервере уже нет: профиль мог остаться здесь.</summary>
        public Dictionary<string, string> Past { get; set; } = [];

        /// <summary>Их правила сжатия: профиль может вернуться на сервер.</summary>
        public Dictionary<string, SnapshotLimits>? PastLimits { get; set; }

        public ProfileNames Names()
        {
            (Server.past, Server.pastLimits) = (Past, PastLimits ?? []);
            return Server;
        }
    }

    Dictionary<string, string> past = [];
    Dictionary<string, SnapshotLimits> pastLimits = [];

    /// <summary>Профили на сервере. Пока первый в main, имени у него может и не быть.</summary>
    public IEnumerable<string> Ids => First is null ? Names.Keys.Append(LauncherConfig.MainProfile).Distinct() : Names.Keys;

    /// <summary>Сколько профилей известно, включая первый.</summary>
    public int Count => Math.Max(1, Ids.Count());

    /// <summary>Записывает, что первый профиль теперь в своей ветке. Имя остаётся прежним.</summary>
    public void Separate(string id)
    {
        if (First is not null) throw new MainMovedException();
        Names[id] = Of(LauncherConfig.MainProfile);
        Names.Remove(LauncherConfig.MainProfile);
        (First, SchemaVersion) = (id, SeparateSchema);
        if (Limits?.Remove(LauncherConfig.MainProfile, out var limits) == true) Limits[id] = limits;
    }

    /// <summary>Начинает запись репозитория, в котором профили сразу лежат в своих ветках.</summary>
    public void Begin(string first) => (First, SchemaVersion) = (first, SeparateSchema);

    /// <summary>То же для пустого сервера по здешней записи.</summary>
    public void StartFrom(ProfileNames local) => (First, SchemaVersion) = (local.First, local.SchemaVersion);

    /// <summary>Это же имя, а если оно занято — с названием компьютера или номером.</summary>
    public string FreeName(string name, string computer)
    {
        if (!IsTaken(name)) return name;
        foreach (var mark in new[] { $" ({computer})" }.Concat(Enumerable.Range(2, 1000).Select(x => " " + x)))
        {
            // Имя компьютера в Windows — до 15 знаков, оно должно поместиться. Своё название может быть и длиннее.
            if (mark.Length > MaxLength * 2 / 3) continue;
            var next = (name.Length + mark.Length > MaxLength ? name[..(MaxLength - mark.Length)].TrimEnd() : name) + mark;
            if (!IsTaken(next)) return next;
        }
        throw new LauncherException($"Не удалось подобрать имя для профиля «{name}».");
    }

    /// <summary>Общие правила сжатия профиля. null — их нет или записаны числа, с которыми сжимать нельзя.</summary>
    public SnapshotLimits? LimitsOf(string id)
    {
        if (id == LauncherConfig.MainProfile && First is not null) id = First;
        var found = Limits?.GetValueOrDefault(id)
            // Перенести профиль из main могла версия, которая об этих правилах не знает.
            ?? (id == First ? Limits?.GetValueOrDefault(LauncherConfig.MainProfile) : null)
            ?? pastLimits.GetValueOrDefault(id);
        return found is { IsValid: true } ? found : null;
    }

    public void SetLimits(string id, SnapshotLimits? limits)
    {
        if (id == LauncherConfig.MainProfile && First is not null) id = First;
        if (limits is null) return;
        limits.Check();
        (Limits ??= [])[id] = limits;
    }

    public void Remove(string id)
    {
        Names.Remove(id);
        Limits?.Remove(id);
    }

    public string Of(string id) => Names.GetValueOrDefault(id) ?? past.GetValueOrDefault(id) ??
        (id == LauncherConfig.MainProfile ? First is null ? MainName : Of(First) : "Профиль " + id);

    public string ToJson() => JsonSerializer.Serialize(this, Settings.Json);

    internal static ProfileNames Parse(string json)
    {
        try
        {
            if (JsonSerializer.Deserialize<ProfileNames>(json, Settings.Json) is { Names: not null } names &&
                (names.First is null || LauncherConfig.IsProfileBranch(LauncherConfig.ProfilePrefix + names.First))) return names;
        }
        catch (JsonException) { /* Причина ниже. */ }
        throw new LauncherException("Не удалось прочитать имена профилей с сервера.");
    }

    /// <summary>Другая версия программы могла записать то, чего эта не понимает и потеряла бы.</summary>
    public void RequireKnownSchema()
    {
        if (SchemaVersion is not (CurrentSchema or SeparateSchema)) throw new LauncherException("Профили изменены более новой версией SnowDepot. Обнови программу и повтори.");
    }

    /// <summary>Имя без лишних пробелов. Ошибка, если оно не подходит.</summary>
    public static string Check(string name)
    {
        name = string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (name.Length == 0) throw new LauncherException("Укажи имя профиля.");
        if (name.Length > MaxLength) throw new LauncherException($"Имя длиннее {MaxLength} знаков.");
        if (name.Any(char.IsControl)) throw new LauncherException("В имени есть недопустимые знаки.");
        return name;
    }

    /// <summary>Занято ли имя другим профилем.</summary>
    public bool IsTaken(string name, string? except = null) => Ids
        .Any(x => x != except && Of(x).Equals(name, StringComparison.CurrentCultureIgnoreCase));

    /// <summary>Имена с прошлой проверки, без сети. null вместо адреса — не сверять, от какого они сервера.</summary>
    public static ProfileNames Known(AppPaths paths, string? address = null) =>
        Read(paths) is { } cache && (address is null || cache.Address == address) ? cache.Names() : new();

    static Cache? Read(AppPaths paths)
    {
        try
        {
            if (!File.Exists(paths.ProfilesFile)) return null;
            var cache = JsonSerializer.Deserialize<Cache>(File.ReadAllText(paths.ProfilesFile), Settings.Json);
            return cache is { Server.Names: not null, Past: not null } ? cache : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Имена по ответу сервера. Обращается к нему, только если запись там новая.</summary>
    internal static ProfileNames Refresh(AppPaths paths, LauncherConfig config, string address, string? head, LogWriter log) =>
        Refresh(paths, address, head, () => Parse(new ServerCatalog(paths, config, address, log).ReadFile(Branch, FileName)));

    /// <summary>То же, но читает запись вызывающий.</summary>
    internal static ProfileNames Refresh(AppPaths paths, string address, string? head, Func<ProfileNames> read)
    {
        if (Read(paths) is { } known && known.Address == address && known.Head == head) return known.Names();
        var names = head is null ? new() : read();
        return names.Remember(paths, address, head);
    }

    internal ProfileNames Remember(AppPaths paths, string address, string? head)
    {
        var old = Read(paths);
        (past, pastLimits) = ([], []);
        if (old is not null && old.Address == address)
        {
            foreach (var (id, name) in old.Past.Concat(old.Server.Names))
                if (!Names.ContainsKey(id)) past[id] = name;
            foreach (var (id, limits) in (old.PastLimits ?? []).Concat(old.Server.Limits ?? []))
                if (past.ContainsKey(id)) pastLimits[id] = limits;
        }
        AtomicFile.Write(paths.ProfilesFile, JsonSerializer.Serialize(new Cache { Address = address, Head = head, Server = this, Past = past, PastLimits = pastLimits }, Settings.Json));
        return this;
    }
}
