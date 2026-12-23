using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace SnowDepot.Tests;

public sealed class UpdateTests : IDisposable
{
    const string Base = "https://github.com/Wdivin/SnowDepot/releases/";

    /// <summary>Файлы «сервера» и сбои, которые он должен изобразить.</summary>
    sealed class Server : HttpMessageHandler
    {
        public readonly Dictionary<string, byte[]> Files = [];
        public readonly List<string> Requests = [];
        public int BreakAfter;
        public bool Unavailable;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!.ToString();
            var from = (int)(request.Headers.Range?.Ranges.First().From ?? 0);
            Requests.Add($"{url}#{from}");
            if (Unavailable) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            if (!Files.TryGetValue(url, out var data)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            Stream body = new MemoryStream(data, from, data.Length - from);
            if (BreakAfter > 0)
            {
                body = new BrokenStream(data, BreakAfter);
                BreakAfter = 0;
            }
            var response = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new StreamContent(body) };
            response.Content.Headers.ContentLength = data.Length - from;
            if (from > 0) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, data.Length - 1, data.Length);
            return Task.FromResult(response);
        }
    }

    sealed class BrokenStream(byte[] data, int limit) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            var left = limit - (int)Position;
            return left <= 0 ? throw new IOException("обрыв") : base.ReadAsync(buffer[..Math.Min(left, buffer.Length)], token);
        }
    }

    readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    readonly Server server = new();
    readonly string root = Path.Combine(Path.GetTempPath(), "SnowDepot-tests-" + Guid.NewGuid().ToString("N"));
    readonly AppPaths paths;
    readonly string installed;
    static readonly string NewExe = Path.Combine(AppContext.BaseDirectory, "snowdepot-cli.exe");
    static readonly string OldExe = Path.Combine(AppContext.BaseDirectory, "FakeGame.exe");

    public UpdateTests()
    {
        paths = new AppPaths(Path.Combine(root, "LocalAppData"), Path.Combine(root, "Public"));
        installed = Path.Combine(root, "app", "Мой SnowDepot.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
        File.Copy(OldExe, installed);
    }

    string PublicKey => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    static string VersionOf(string file) => FileVersionInfo.GetVersionInfo(file).FileVersion!;
    static Version New => Version.Parse(VersionOf(NewExe));

    UpdateService Service(string current = "0.0.1.0") => new(paths, installed, Version.Parse(current),
        new UpdateTransfer(new HttpClient(server), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(1)), PublicKey);

    void Publish(string? version = null, string? tag = null, byte[]? file = null)
    {
        var exe = File.ReadAllBytes(NewExe);
        var manifest = ReleaseManifest.Sign(version ?? VersionOf(NewExe), Convert.ToHexString(SHA256.HashData(exe)), key);
        var json = Encoding.UTF8.GetBytes(manifest.ToJson());
        if (tag is null) server.Files[Base + "latest/download/release.json"] = json;
        tag ??= "v" + UpdateService.Display(Version.Parse(manifest.Version));
        server.Files[$"{Base}download/{tag}/release.json"] = json;
        server.Files[$"{Base}download/{tag}/SnowDepot.exe"] = file ?? exe;
    }

    [Theory]
    [InlineData("0.3.0.0", "0.2.0.0", true)]
    [InlineData("0.2.0.0", "0.2.0.3", true)]
    [InlineData("0.2.0.3", "0.2.0.2", true)]
    [InlineData("0.2.0.1", "0.2.0.0", false)]
    [InlineData("0.2.0.0", "0.2.0.0", false)]
    [InlineData("0.1.9.0", "0.2.0.1", false)]
    public void Versions_are_compared(string next, string current, bool expected) =>
        Assert.Equal(expected, UpdateService.Newer(Version.Parse(next), Version.Parse(current)));

    [Fact]
    public void Foreign_signature_is_rejected()
    {
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var good = ReleaseManifest.Sign("1.0.0.0", new string('A', 64), key);
        Assert.Equal(good, ReleaseManifest.Verify(good.ToJson(), PublicKey));
        Assert.Throws<InvalidDataException>(() => ReleaseManifest.Verify(ReleaseManifest.Sign("1.0.0.0", new string('A', 64), other).ToJson(), PublicKey));
        Assert.Throws<InvalidDataException>(() => ReleaseManifest.Verify((good with { Version = "2.0.0.0" }).ToJson(), PublicKey));
        Assert.Throws<InvalidDataException>(() => ReleaseManifest.Verify((good with { Hash = new string('B', 64) }).ToJson(), PublicKey));
        Assert.Throws<InvalidDataException>(() => ReleaseManifest.Verify("{}", PublicKey));
    }

    [Fact]
    public async Task No_releases_is_not_an_error()
    {
        Assert.Null(await Service().Find(UpdateChannel.Stable, default));
        Assert.Null(await Service().Find(UpdateChannel.Off, default));
    }

    [Fact]
    public async Task Preview_is_offered_only_in_its_channel()
    {
        Publish("0.1.0.0");
        Publish("9.0.0.2", "v9.0.0-rc.2");
        server.Files["https://api.github.com/repos/Wdivin/SnowDepot/releases?per_page=100"] = Encoding.UTF8.GetBytes(
            """[{"tag_name":"v9.0.0-rc.2","prerelease":true,"draft":false},{"tag_name":"v9.0.0-rc.3","prerelease":true,"draft":true},{"tag_name":"мусор","prerelease":true,"draft":false}]""");
        Assert.Equal("0.1.0", (await Service().Find(UpdateChannel.Stable, default))!.Display);
        Assert.Equal("9.0.0-rc.2", (await Service().Find(UpdateChannel.Preview, default))!.Display);
        Assert.Null(await Service("9.0.0.0").Find(UpdateChannel.Preview, default));
    }

    [Fact]
    public async Task Interrupted_download_continues_and_installs()
    {
        Publish();
        var service = Service();
        var update = (await service.Find(UpdateChannel.Stable, default))!;
        server.BreakAfter = 5000;
        await service.Download(update, null, default);
        Assert.Contains(server.Requests, x => x.EndsWith("SnowDepot.exe#5000"));

        // Повторный запуск программы не скачивает готовый файл заново.
        var count = server.Requests.Count;
        var next = Service();
        await next.Download(update, null, default);
        Assert.Equal(count, server.Requests.Count);
        Assert.Equal(update, next.Ready);

        var staged = Path.Combine(root, "app", ".update", "SnowDepot.exe");
        Assert.Equal(installed, UpdateService.Install(paths, staged, int.MaxValue, Path.GetFileName(installed), PublicKey));
        Assert.Equal(New, Version.Parse(VersionOf(installed)));
        Assert.Equal("0.0.1.0", VersionOf(installed + ".previous"));

        Service(VersionOf(NewExe)).CleanUp();
        Assert.False(Directory.Exists(Path.Combine(root, "app", ".update")));
    }

    [Fact]
    public async Task Changed_file_is_not_accepted()
    {
        var bytes = File.ReadAllBytes(NewExe);
        bytes[^1] ^= 1;
        Publish(file: bytes);
        var service = Service();
        var update = (await service.Find(UpdateChannel.Stable, default))!;
        await Assert.ThrowsAsync<InvalidDataException>(() => service.Download(update, null, default));
        Assert.Null(service.Ready);
        Assert.False(service.StartInstaller(false));
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "app", ".update")));
    }

    [Fact]
    public async Task Failing_server_is_reported_after_retries()
    {
        server.Unavailable = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => Service().Find(UpdateChannel.Stable, default));
        Assert.Equal(3, server.Requests.Count);
    }

    [Fact]
    public async Task Update_waits_for_the_game_session()
    {
        Publish();
        var service = Service();
        await service.Download((await service.Find(UpdateChannel.Stable, default))!, null, default);
        var staged = Path.Combine(root, "app", ".update", "SnowDepot.exe");
        using (SessionLock.Acquire(paths))
            Assert.Throws<LauncherException>(() => UpdateService.Install(paths, staged, int.MaxValue, Path.GetFileName(installed), PublicKey));
        File.WriteAllText(paths.SessionRecordFile, "{}");
        Assert.False(service.StartInstaller(false));
        Assert.Equal("0.0.1.0", VersionOf(installed));
        Assert.Throws<InvalidOperationException>(() => UpdateService.Install(paths, staged, int.MaxValue, @"..\other.exe", PublicKey));
    }

    public void Dispose()
    {
        key.Dispose();
        Directory.Delete(root, recursive: true);
    }
}
