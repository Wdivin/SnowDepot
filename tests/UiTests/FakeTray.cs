using SnowDepot.App;

namespace SnowDepot.Tests;

sealed class FakeTray : ITray
{
    public List<string> Messages { get; } = [];
    public void Notify(string title, string text) => Messages.Add($"{title}: {text}");
}
