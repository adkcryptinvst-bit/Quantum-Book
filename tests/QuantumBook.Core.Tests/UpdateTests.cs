using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using QuantumBook.Core.Updates;

namespace QuantumBook.Core.Tests;

public sealed class UpdateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 16, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("build-57-main", 57, "main")]
    [InlineData("build-61-pr8", 61, "pr8")]
    public void Тег_сборки_разбирается(string tag, int run, string channel)
    {
        Assert.Equal((run, channel), ReleaseCatalog.TryParseTag(tag));
        Assert.Equal(tag, ReleaseCatalog.Tag(run, channel));
    }

    [Theory]
    [InlineData("v0.1.0")]
    [InlineData("build-0-main")]
    [InlineData("build-57-dev")]
    [InlineData("build-57-pr")]
    [InlineData("build-57-main-x")]
    public void Чужие_теги_не_принимаются(string tag) => Assert.Null(ReleaseCatalog.TryParseTag(tag));

    [Fact]
    public void Список_выпусков_без_черновиков_чужих_тегов_и_неполных_сборок()
    {
        var json = Releases(
            Release("build-60-main"),
            Release("build-61-pr8", prerelease: true),
            Release("build-62-main", draft: true),
            Release("v1.0"),
            Release("build-63-main", withChecksum: false),
            Release("build-64-main", url: "http://example.com/QuantumBook-win-x64.zip"));
        var builds = ReleaseCatalog.Parse(Encoding.UTF8.GetBytes(json));
        Assert.Equal(["build-60-main", "build-61-pr8"], builds.Select(b => b.Tag));
        Assert.Equal(123_456, builds[0].ZipBytes);
    }

    [Fact]
    public void Выбор_только_своего_канала_и_только_новее()
    {
        var builds = ReleaseCatalog.Parse(Encoding.UTF8.GetBytes(Releases(
            Release("build-50-main"), Release("build-58-main"), Release("build-59-pr8"), Release("build-61-pr8"), Release("build-62-pr9"))));
        Assert.Equal("build-58-main", ReleaseCatalog.Choose(builds, "main", 50)?.Tag);
        Assert.Null(ReleaseCatalog.Choose(builds, "main", 58));
        Assert.Equal("build-61-pr8", ReleaseCatalog.Choose(builds, "pr8", 58)?.Tag);
        Assert.Null(ReleaseCatalog.Choose(builds, "pr8", 61));
    }

    [Theory]
    [InlineData("ABCDEF0123456789abcdef0123456789ABCDEF0123456789abcdef0123456789  QuantumBook-win-x64.zip\n", "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789")]
    [InlineData("abc  x.zip", null)]
    [InlineData("", null)]
    public void Контрольная_сумма_из_файла(string text, string? expected) => Assert.Equal(expected, ReleaseCatalog.ParseChecksum(text));

    [Fact]
    public void Сведения_о_сборке_из_build_json()
    {
        using var home = new TempHome();
        Assert.Null(BuildInfo.Read(home.Root));
        File.WriteAllText(Path.Combine(home.Root, BuildInfo.FileName), BuildJson(61, "pr8"));
        var info = BuildInfo.Read(home.Root)!;
        Assert.Equal(61, info.Run);
        Assert.Equal(8, info.PullRequest);
        Assert.Equal("0.4.61 · тестовая PR #8 · 0123456", info.Describe());
        File.WriteAllText(Path.Combine(home.Root, BuildInfo.FileName), BuildJson(62, "main"), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Assert.Equal(62, BuildInfo.Read(home.Root)?.Run);
        File.WriteAllText(Path.Combine(home.Root, BuildInfo.FileName), """{"run":5,"channel":"beta","version":"0.4.5"}""");
        Assert.Null(BuildInfo.Read(home.Root));
    }

    [Fact]
    public async Task Установка_проверяет_контрольную_сумму_и_кладёт_сборку_в_versions()
    {
        using var home = new TempHome();
        var app = Path.Combine(home.Root, "app");
        var zip = BuildZip(61, "pr8");
        using var http = new HttpClient(new FakeGitHub { Files = { ["https://example.com/61.zip"] = zip, ["https://example.com/61.sha"] = Sha(zip) } });
        var installer = new UpdateInstaller(http, app);
        var exe = await installer.InstallAsync(Build(61, "pr8"), null, TestContext.Current.CancellationToken);
        Assert.Equal(Path.Combine(app, "versions", "build-61-pr8", "QuantumBook.exe"), exe);
        Assert.True(UpdateInstaller.IsComplete(Path.GetDirectoryName(exe)!, 61));
        Assert.Equal(["build-61-pr8"], Directory.GetFileSystemEntries(installer.VersionsDirectory).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Испорченный_архив_не_устанавливается_и_не_оставляет_мусора()
    {
        using var home = new TempHome();
        var app = Path.Combine(home.Root, "app");
        var zip = BuildZip(61, "pr8");
        var wrong = SHA256.HashData(Encoding.UTF8.GetBytes("другое"));
        using var http = new HttpClient(new FakeGitHub { Files = { ["https://example.com/61.zip"] = zip, ["https://example.com/61.sha"] = Encoding.ASCII.GetBytes(Convert.ToHexStringLower(wrong) + "  QuantumBook-win-x64.zip") } });
        var installer = new UpdateInstaller(http, app);
        var error = await Assert.ThrowsAsync<UpdateException>(() => installer.InstallAsync(Build(61, "pr8"), null, TestContext.Current.CancellationToken));
        Assert.Contains("контрольная сумма", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(installer.VersionsDirectory));
    }

    [Fact]
    public async Task Архив_с_другим_номером_сборки_отклоняется()
    {
        using var home = new TempHome();
        var zip = BuildZip(60, "pr8");
        using var http = new HttpClient(new FakeGitHub { Files = { ["https://example.com/61.zip"] = zip, ["https://example.com/61.sha"] = Sha(zip) } });
        var installer = new UpdateInstaller(http, Path.Combine(home.Root, "app"));
        await Assert.ThrowsAsync<UpdateException>(() => installer.InstallAsync(Build(61, "pr8"), null, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFileSystemEntries(installer.VersionsDirectory));
    }

    [Fact]
    public void Уборка_оставляет_три_новые_и_не_трогает_работающую()
    {
        using var home = new TempHome();
        var installer = new UpdateInstaller(new HttpClient(), Path.Combine(home.Root, "app"));
        foreach (var run in new[] { 50, 51, 52, 53, 54, 55 }) Directory.CreateDirectory(installer.DirectoryOf($"build-{run}-main"));
        Directory.CreateDirectory(Path.Combine(installer.VersionsDirectory, "посторонняя"));
        var removed = installer.Prune(3, installer.DirectoryOf("build-50-main"));
        Assert.Equal(["build-52-main", "build-51-main"], removed);
        var left = Directory.GetDirectories(installer.VersionsDirectory).Select(Path.GetFileName).Order(StringComparer.Ordinal);
        Assert.Equal(["build-50-main", "build-53-main", "build-54-main", "build-55-main", "посторонняя"], left);
    }

    [Fact]
    public async Task Проверка_ставит_новую_сборку_своего_канала()
    {
        using var home = new TempHome();
        var app = Path.Combine(home.Root, "app");
        new UpdateState { Channel = "pr8" }.Write(app);
        var zip = BuildZip(61, "pr8");
        var github = new FakeGitHub
        {
            Files =
            {
                ["https://api.github.com/repos/adkcryptinvst-bit/Quantum-Book/pulls/8"] = Encoding.UTF8.GetBytes("""{"state":"open"}"""),
                ["https://api.github.com/repos/adkcryptinvst-bit/Quantum-Book/releases?per_page=100"] = Encoding.UTF8.GetBytes(Releases(Release("build-61-pr8"), Release("build-62-main"))),
                ["https://example.com/61.zip"] = zip,
                ["https://example.com/61.sha"] = Sha(zip),
            },
        };
        using var http = new HttpClient(github);
        var checker = new UpdateChecker(http, app, new BuildInfo(59, "pr8", "0.4.59", "abc"), null, new ManualTimeProvider(Now));
        var result = await checker.CheckAsync(null, TestContext.Current.CancellationToken);
        Assert.Equal("build-61-pr8", result.Installed?.Tag);
        Assert.Equal("build-61-pr8", UpdateState.Read(app).PendingTag);
        Assert.Equal(Now, UpdateState.Read(app).LastCheck);

        // Вторая проверка: та же сборка уже ждёт запуска — ничего не скачивается.
        github.Requests.Clear();
        var again = await checker.CheckAsync(null, TestContext.Current.CancellationToken);
        Assert.Null(again.Installed);
        Assert.Contains("готова", again.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(github.Requests, r => r.Contains("example.com", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Закрытый_PR_переводит_на_рабочие_сборки()
    {
        using var home = new TempHome();
        var app = Path.Combine(home.Root, "app");
        new UpdateState { Channel = "pr8" }.Write(app);
        var zip = BuildZip(62, "main");
        using var http = new HttpClient(new FakeGitHub
        {
            Files =
            {
                ["https://api.github.com/repos/adkcryptinvst-bit/Quantum-Book/pulls/8"] = Encoding.UTF8.GetBytes("""{"state":"closed"}"""),
                ["https://api.github.com/repos/adkcryptinvst-bit/Quantum-Book/releases?per_page=100"] = Encoding.UTF8.GetBytes(Releases(Release("build-61-pr8"), Release("build-62-main", zip: "https://example.com/62.zip", checksum: "https://example.com/62.sha"))),
                ["https://example.com/62.zip"] = zip,
                ["https://example.com/62.sha"] = Sha(zip),
            },
        });
        var checker = new UpdateChecker(http, app, new BuildInfo(61, "pr8", "0.4.61", "abc"), null, new ManualTimeProvider(Now));
        var result = await checker.CheckAsync(null, TestContext.Current.CancellationToken);
        Assert.Equal("build-62-main", result.Installed?.Tag);
        Assert.Equal("main", UpdateState.Read(app).Channel);
    }

    [Fact]
    public async Task Ограничение_GitHub_видно_и_не_ломает_состояние()
    {
        using var home = new TempHome();
        var app = Path.Combine(home.Root, "app");
        using var http = new HttpClient(new FakeGitHub { Status = HttpStatusCode.Forbidden });
        var checker = new UpdateChecker(http, app, new BuildInfo(61, "main", "0.4.61", "abc"), null, new ManualTimeProvider(Now));
        var result = await checker.CheckAsync(null, TestContext.Current.CancellationToken);
        Assert.Null(result.Installed);
        Assert.Contains("GitHub ограничил запросы (403)", result.Message, StringComparison.Ordinal);
        Assert.Equal(result.State.LastError, UpdateState.Read(app).LastError);
    }

    [Fact]
    public async Task Сборка_разработчика_не_обновляется()
    {
        using var home = new TempHome();
        var github = new FakeGitHub();
        using var http = new HttpClient(github);
        var checker = new UpdateChecker(http, Path.Combine(home.Root, "app"), BuildInfo.Developer, null, new ManualTimeProvider(Now));
        var result = await checker.CheckAsync(null, TestContext.Current.CancellationToken);
        Assert.Contains("выключено", result.Message, StringComparison.Ordinal);
        Assert.Empty(github.Requests);
    }

    private static ReleaseBuild Build(int run, string channel) =>
        new(run, channel, ReleaseCatalog.Tag(run, channel), new Uri($"https://example.com/{run}.zip"), new Uri($"https://example.com/{run}.sha"), 1);

    private static string BuildJson(int run, string channel) =>
        $$"""{"run":{{run}},"channel":"{{channel}}","version":"0.4.{{run}}","commit":"0123456789abcdef"}""";

    private static byte[] BuildZip(int run, string channel)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var exe = new StreamWriter(archive.CreateEntry("QuantumBook.exe").Open())) exe.Write("MZ");
            using (var info = new StreamWriter(archive.CreateEntry("build.json").Open())) info.Write(BuildJson(run, channel));
            using (var dll = new StreamWriter(archive.CreateEntry("runtimes/win-x64/native/x.dll").Open())) dll.Write("x");
        }

        return memory.ToArray();
    }

    private static byte[] Sha(byte[] data) =>
        Encoding.ASCII.GetBytes(Convert.ToHexStringLower(SHA256.HashData(data)) + "  QuantumBook-win-x64.zip\n");

    private static string Releases(params string[] releases) => "[" + string.Join(",", releases) + "]";

    private static string Release(string tag, bool prerelease = false, bool draft = false, bool withChecksum = true, string? url = null, string? zip = null, string? checksum = null)
    {
        var run = ReleaseCatalog.TryParseTag(tag)?.Run ?? 0;
        var zipUrl = url ?? zip ?? $"https://example.com/{run}.zip";
        var assets = $$"""{"name":"QuantumBook-win-x64.zip","size":123456,"browser_download_url":"{{zipUrl}}"}""";
        if (withChecksum) assets += $$""",{"name":"QuantumBook-win-x64.zip.sha256","size":90,"browser_download_url":"{{checksum ?? $"https://example.com/{run}.sha"}}"}""";
        return $$"""{"tag_name":"{{tag}}","draft":{{(draft ? "true" : "false")}},"prerelease":{{(prerelease ? "true" : "false")}},"assets":[{{assets}}]}""";
    }

    /// <summary>Поддельный GitHub: отдаёт файлы по точному адресу, остальное — 404.</summary>
    internal sealed class FakeGitHub : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);
        public List<string> Requests { get; } = [];
        public HttpStatusCode? Status { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.ToString();
            lock (Requests) Requests.Add(uri);
            if (Status is { } status) return Task.FromResult(new HttpResponseMessage(status));
            return Task.FromResult(Files.TryGetValue(uri, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
