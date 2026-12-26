using System.Text.Json;
using System.Text.Json.Serialization;

namespace SnowDepot;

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

    public int SchemaVersion { get; set; } = CurrentSchema;

    /// <summary>Номер профиля и его имя.</summary>
    public Dictionary<string, string> Names { get; set; } = [];

    [JsonExtensionData] public Dictionary<string, JsonElement>? Other { get; set; }

    /// <summary>Ответ сервера, запомненный на этом компьютере.</summary>
    sealed class Cache
    {
        public string Address { get; set; } = "";
        public string? Head { get; set; }
        public ProfileNames Server { get; set; } = new();

        /// <summary>Имена, которых на сервере уже нет: профиль мог остаться здесь.</summary>
        public Dictionary<string, string> Past { get; set; } = [];

        public ProfileNames Names()
        {
            Server.past = Past;
            return Server;
        }
    }

    Dictionary<string, string> past = [];

    /// <summary>Сколько профилей известно, включая первый.</summary>
    public int Count => Names.Keys.Append(LauncherConfig.MainProfile).Distinct().Count();

    public string Of(string id) => Names.GetValueOrDefault(id) ?? past.GetValueOrDefault(id) ??
        (id == LauncherConfig.MainProfile ? MainName : "Профиль " + id);

    public string ToJson() => JsonSerializer.Serialize(this, Settings.Json);

    static ProfileNames Parse(string json)
    {
        try
        {
            if (JsonSerializer.Deserialize<ProfileNames>(json, Settings.Json) is { Names: not null } names) return names;
        }
        catch (JsonException) { /* Причина ниже. */ }
        throw new LauncherException("Не удалось прочитать имена профилей с сервера.");
    }

    /// <summary>Другая версия программы могла записать то, чего эта не понимает и потеряла бы.</summary>
    public void RequireKnownSchema()
    {
        if (SchemaVersion != CurrentSchema) throw new LauncherException("Профили изменены более новой версией SnowDepot. Обнови программу и повтори.");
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
    public bool IsTaken(string name, string? except = null) => Names.Keys.Append(LauncherConfig.MainProfile).Distinct()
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
    internal static ProfileNames Refresh(AppPaths paths, LauncherConfig config, string address, string? head, LogWriter log)
    {
        if (Read(paths) is { } known && known.Address == address && known.Head == head) return known.Names();
        var names = head is null ? new() : Parse(new ServerCatalog(paths, config, address, log).ReadFile(Branch, FileName));
        return names.Remember(paths, address, head);
    }

    internal ProfileNames Remember(AppPaths paths, string address, string? head)
    {
        var old = Read(paths);
        past = [];
        if (old is not null && old.Address == address)
            foreach (var (id, name) in old.Past.Concat(old.Server.Names))
                if (!Names.ContainsKey(id)) past[id] = name;
        AtomicFile.Write(paths.ProfilesFile, JsonSerializer.Serialize(new Cache { Address = address, Head = head, Server = this, Past = past }, Settings.Json));
        return this;
    }
}
