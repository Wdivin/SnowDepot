using System.Globalization;

namespace SnowDepot.Tests;

public sealed class SummaryTests
{
    /// <summary>Сокращённый файл игры: пустое имя свойства и нулевые байты в конце настоящие.</summary>
    public static string SaveText(string level = "level_us_16_01", long money = 1234567, int rank = 27, string time = "0x000001a2b3c4d5e6") =>
        $$$$"""
        {"CompleteSave":{"SslType":"CompleteSave","SslValue":{"":0,"lastLoadedLevel":"{{{{level}}}}",
        "saveTime":{"timestamp":"{{{{time}}}}"},"persistentProfileData":{"money":{{{{money}}}},"rank":{{{{rank}}}},"experience":5}}},"cfg_version":1}
        """ + "\0\0";

    [Fact]
    public void Game_save_is_summarized()
    {
        var summary = SaveSummary.TryParse(SaveText())!;
        Assert.Equal(1234567, summary.Money);
        Assert.Equal(27, summary.Rank);
        Assert.Equal("Вашингтон, Бухта Солес", summary.Place);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(long.Parse("01a2b3c4d5e6", NumberStyles.HexNumber)), summary.SavedAt);
    }

    [Theory]
    [InlineData("level_us_01_02", "Мичиган, Смитвиллская дамба")]
    [InlineData("LEVEL_RU_02_01_CROP", "Таймыр, Карьер")]
    [InlineData("level_ru_08_03", "Белозерские Пашни, Основной район")]
    [InlineData("level_us_19_09", "Швейцария")]
    [InlineData("level_us_77_01", "Регион US_77")]
    [InlineData("level_trial_01", null)]
    [InlineData("", null)]
    public void Map_code_becomes_a_name(string level, string? expected) =>
        Assert.Equal(expected, new SaveSummary(0, 0, level, null).Place);

    [Theory]
    [InlineData("")]
    [InlineData("не JSON")]
    [InlineData("[1]")]
    [InlineData("{}")]
    [InlineData("""{"CompleteSave":{"SslValue":{"persistentProfileData":5}}}""")]
    public void Unknown_format_means_no_data(string text) => Assert.Null(SaveSummary.TryParse(text));

    [Fact]
    public void Odd_values_do_not_break_reading()
    {
        var summary = SaveSummary.TryParse("""{"x":{"SslValue":{"lastLoadedLevel":7,"saveTime":{"timestamp":"0xzz"},"persistentProfileData":{"money":"много","rank":1e99}}}}""")!;
        Assert.Equal(new SaveSummary(0, 0, null, null), summary);
    }

    [Theory]
    [InlineData("CompleteSave.cfg", true)]
    [InlineData("completesave2.dat", true)]
    [InlineData("CommonSslSave.cfg", false)]
    public void Only_game_slots_are_read(string name, bool expected) => Assert.Equal(expected, SaveSummary.IsSaveSlot(name));
}
