namespace SnowDepot.Tests;

public sealed class SettingsTests : IDisposable
{
    readonly string file = Path.Combine(Path.GetTempPath(), $"SnowDepot-tests-{Guid.NewGuid():N}.json");
    readonly AppPaths paths = new(@"C:\Local", @"C:\Public");
    public void Dispose() => File.Delete(file);

    [Theory]
    [InlineData("""{ "History": { "Compact": "true" } }""")]
    [InlineData("""{ "History": { "MinSnapshots": 5, "MaxSnapshots": 5 } }""")]
    [InlineData("""{ "Logs": { "Retention": 0 } }""")]
    [InlineData("""{ "Git": { "Remote": "--upload-pack=x" } }""")]
    [InlineData("""{ "Git": { "Branch": "  " } }""")]
    [InlineData("""{ "Git": { "NetworkTimeoutSeconds": 1 } }""")]
    [InlineData("""{ "Git": null }""")]
    [InlineData("""{ "Folders": { "SharedSaves": "relative\\path" } }""")]
    [InlineData("""{ "SchemaVersion": 2 }""")]
    [InlineData("{ broken")]
    public void Invalid_settings_are_rejected(string json)
    {
        File.WriteAllText(file, json);
        Assert.Throws<LauncherException>(() => LauncherConfig.Resolve(Settings.Load(file), paths));
    }

    [Fact]
    public void Empty_folder_means_default()
    {
        var settings = new Settings { Folders = { GameExe = @"C:\Game\SnowRunner.exe", SharedSaves = @"%SystemDrive%\Saves\" } };
        settings.Save(file);
        var config = LauncherConfig.Resolve(Settings.Load(file), paths);
        Assert.Equal(Environment.ExpandEnvironmentVariables(@"%SystemDrive%\Saves"), config.SharedSaves);
        Assert.Equal(@"C:\Local\SnowDepot\SavesRepo", config.Repository);
        Assert.Equal(@"C:\Game", config.GameWorkingDirectory);

        settings.Folders.SharedSaves = null;
        Assert.Equal(@"C:\Public\Documents\Steam\RUNE\1465360\remote", LauncherConfig.Resolve(settings, paths).SharedSaves);
    }
}
