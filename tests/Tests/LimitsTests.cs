using System.Text.Json;

namespace SnowDepot.Tests;

/// <summary>Правила сжатия у каждого профиля свои и общие для всех компьютеров.</summary>
public sealed class LimitsTests : LocalBase
{
    static void Set(Computer pc, string id, SnapshotLimits limits) => pc.Do(x => x.SetLimits(new Dictionary<string, SnapshotLimits> { [id] = limits }));

    static SnapshotLimits? Read(Computer pc, string id, bool refresh = true) =>
        ProfileList.ReadLimits(pc.Config, pc.Paths, refresh).Single(x => x.Id == id).Limits;

    [Fact]
    public void Rules_belong_to_a_profile_and_reach_other_computers()
    {
        using var box = new Sandbox();
        var pc = First(box);
        var other = Second(box);
        // У компьютера в настройках: сжимать при 3, оставлять 1.
        Set(other, "main", new(true, 5, 2));
        Assert.Null(Read(pc, "main", refresh: false));
        // Этот компьютер о новых правилах ещё не знает, но перед сжатием спрашивает сервер.
        for (var i = 0; i < 3; i++) box.Run("play");
        Assert.Equal(4, box.SnapshotCount);
        Assert.Equal(new(true, 5, 2), Read(pc, "main", refresh: false));
        box.Run("play");
        Assert.Equal(2, box.SnapshotCount);

        // Новый профиль начинает с правил выбранного, дальше они независимы.
        var id = other.Create("Маша", new ProfileSource.Saves());
        Assert.Equal(new(true, 5, 2), Read(pc, id));
        Set(other, id, new(false, 5, 2));
        Assert.Equal((new(true, 5, 2), new(false, 5, 2)), (Read(pc, "main")!, Read(pc, id)!));

        // Имена, перенос из main и удаление правила не задевают.
        pc.Do(x => x.RenameProfile("main", "Андрей"));
        pc.Do(x => x.Separate());
        Assert.Equal(new(true, 5, 2), Read(pc, pc.Config.ProfileId));
        Assert.True(ProfileList.ReadLimits(pc.Config, pc.Paths, refresh: false).Single(x => x.Selected) is { Name: "Андрей" });
        pc.Do(x => x.DeleteProfile(id));
        Assert.DoesNotContain(id, Sandbox.Git(box.Server, "show", "snowdepot/profiles:profiles.json"));
        other.Do(x => x.SetLimits(new Dictionary<string, SnapshotLimits> { [id] = new(true, 9, 3) }), expected: false);
        Assert.Contains("уже удалён", other.Error);

        // Сыгранное возвращает профиль на сервер вместе с правилами.
        other.Commit("7");
        other.Do(x => x.Sync());
        Assert.Equal(new(false, 5, 2), Read(pc, id));
    }

    [Fact]
    public void Raised_limit_stops_a_computer_that_has_not_seen_it()
    {
        using var box = new Sandbox();
        var pc = First(box);
        Set(pc, "main", new(true, 3, 1));
        box.Run("play");
        Assert.Equal(2, box.SnapshotCount);
        Set(Second(box), "main", new(true, 30, 5));
        Assert.Equal(3, Read(pc, "main", refresh: false)!.Max);
        box.Run("play");
        Assert.Equal((3, 30), (box.SnapshotCount, Read(pc, "main", refresh: false)!.Max));
        Set(pc, "main", new(false, 2, 1));
        box.Run("play");
        Assert.Equal(4, box.SnapshotCount);
    }

    [Fact]
    public void Rules_need_a_server_and_valid_numbers()
    {
        using var box = new Sandbox();
        var pc = First(box);
        foreach (var bad in new SnapshotLimits[] { new(true, 2, 2), new(true, 0, 0), new(true, 5, -1) })
            pc.Do(x => x.SetLimits(new Dictionary<string, SnapshotLimits> { ["main"] = bad }), expected: false);
        box.Disconnect();
        pc.Do(x => x.SetLimits(new Dictionary<string, SnapshotLimits> { ["main"] = new(true, 5, 2) }), expected: false);
        Assert.Contains("Нет связи", pc.Error);
        box.Connect();
        Assert.Null(Read(pc, "main"));
    }

    [Fact]
    public void Rules_live_without_a_server_and_follow_a_connection()
    {
        using var box = new Sandbox();
        var pc = Alone(box);
        var id = pc.Config.ProfileId;
        Set(pc, id, new(true, 4, 2));
        for (var i = 0; i < 2; i++) box.Run("play");
        Assert.Equal(3, box.SnapshotCount);
        box.Run("play");
        Assert.Equal(2, box.SnapshotCount);
        pc.Do(x => x.Connect(box.Server));
        Assert.Equal(new(true, 4, 2), Read(Join(box, "Second"), id));
        pc.Do(x => x.Disconnect());
        Assert.Equal(new(true, 4, 2), Read(pc, id));
    }

    [Fact]
    public void Broken_or_foreign_rules_are_ignored()
    {
        // Версия без общих правил переносит профиль из main, а раздел оставляет как был.
        var names = ProfileNames.Parse("""{ "SchemaVersion": 2, "First": "0123abcd", "Names": { "0123abcd": "А", "0123abce": "Б" }, "Limits": { "main": { "Compact": true, "Max": 30, "Min": 5 }, "0123abce": { "Compact": true, "Max": 1, "Min": 5 } } }""");
        Assert.Equal(new(true, 30, 5), names.LimitsOf("0123abcd"));
        Assert.Equal(new(true, 30, 5), names.LimitsOf("main"));
        Assert.Null(names.LimitsOf("0123abce"));
        Assert.Null(names.LimitsOf("0123abcf"));
        names.SetLimits("main", new(true, 8, 4));
        Assert.Equal(new(true, 8, 4), ProfileNames.Parse(names.ToJson()).LimitsOf("0123abcd"));
        Assert.DoesNotContain("IsValid", names.ToJson());
        // Так же раздел переживает запись прежними версиями: неизвестное они сохраняют.
        var later = ProfileNames.Parse("""{ "Names": {}, "Будущее": { "a": 1 } }""");
        Assert.Equal(1, JsonDocument.Parse(later.ToJson()).RootElement.GetProperty("Будущее").GetProperty("a").GetInt32());
    }
}
