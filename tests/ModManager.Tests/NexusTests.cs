using System.Net;
using ModManager.Core;
using Xunit;

namespace ModManager.Tests;

public class NexusTests
{
    static readonly long Later = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();

    static (NexusClient, FakeHttp) Make(bool premium, string? key = "hemlig")
    {
        var http = new FakeHttp(r => r.RequestUri!.Host == "cdn" ? FakeHttp.Bytes([1, 2, 3]) : r.RequestUri.AbsolutePath switch
        {
            "/v1/users/validate.json" => r.Headers.GetValues("apikey").Single() == "hemlig"
                ? FakeHttp.Json($$"""{"user_id":42,"name":"Test","is_premium":{{(premium ? "true" : "false")}}}""") : new(HttpStatusCode.Unauthorized),
            "/v1/games/dirttown/mods/1/files/2.json" => FakeHttp.Json("""{"file_id":2,"name":"M","version":"1.0","file_name":"M-1-1-0-1700000000.zip"}"""),
            "/v1/games/dirttown/mods/1/files/9.json" => FakeHttp.Json("""{"file_id":9,"name":"M","file_name":"../x.zip"}"""),
            "/v1/games/dirttown/mods/1/files/2/download_link.json" or "/v1/games/dirttown/mods/1/files/9/download_link.json" => FakeHttp.Json("""[{"URI":"https://cdn/f"}]"""),
            "/v1/games/dirttown/mods/1/files.json" => FakeHttp.Json("""
                {"files":[{"file_id":2,"name":"M","file_name":"a"},{"file_id":5,"name":"M","version":"3","file_name":"c"}],
                 "file_updates":[{"old_file_id":2,"new_file_id":4},{"old_file_id":4,"new_file_id":5}]}
                """),
            _ => new(HttpStatusCode.NotFound),
        });
        return (new NexusClient(new HttpClient(http), new HttpClient(http), new MemorySecrets { Value = key }, "0.1.0"), http);
    }

    [Theory]
    [InlineData("https://dirttown/mods/1/files/2")]
    [InlineData("nxm://dirttown/collections/a/revisions/1")]
    [InlineData("nxm://dirttown/mods/x/files/2")]
    [InlineData("--flagga")]
    [InlineData(null)]
    public void RejectsOtherLinks(string? text) => Assert.Null(NxmLink.TryParse(text));

    [Fact] public void ParsesLinkAndHidesKey()
    {
        var link = NxmLink.TryParse("nxm://dirttown/mods/1/files/2?key=aB%2B1&expires=99&user_id=42")!;
        Assert.Equal(new NxmLink("dirttown", 1, 2, "aB+1", 99, 42), link);
        Assert.DoesNotContain("aB", link.ToString());
    }

    [Fact] public async Task FreeUserDownloadsWithSiteKey()
    {
        using var s = new Sandbox();
        var (nexus, http) = Make(false);
        var (path, origin) = await nexus.DownloadAsync(new NxmLink("dirttown", 1, 2, "a+b", Later, 42), Path.Combine(s.Dir, "dl"));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(path));
        Assert.Equal((1, 2, "1.0"), (origin.NexusModId, origin.NexusFileId, origin.Version));
        Assert.Contains($"?key=a%2Bb&expires={Later}&user_id=42", http.Requests.Single(r => r.RequestUri!.AbsolutePath.EndsWith("download_link.json")).RequestUri!.Query);
        // API-nyckeln får bara gå till Nexus API, inte till filservern.
        Assert.False(http.Requests.Single(r => r.RequestUri!.Host == "cdn").Headers.Contains("apikey"));
    }

    [Fact] public async Task RefusesBadLinks()
    {
        using var s = new Sandbox();
        var (free, _) = Make(false);
        async Task<string> Err(NexusClient c, NxmLink l) => (await Assert.ThrowsAsync<UserException>(() => c.DownloadAsync(l, s.Dir))).Key;
        Assert.Equal("err.nxmGame", await Err(free, new("skyrim", 1, 2, "k", Later, 42)));
        Assert.Equal("err.nxmExpired", await Err(free, new("dirttown", 1, 2, "k", 1, 42)));
        Assert.Equal("err.nxmUser", await Err(free, new("dirttown", 1, 2, "k", Later, 7)));
        Assert.Equal("err.nexusPremium", await Err(free, new("dirttown", 1, 2, null, null, null)));
        Assert.Equal("err.nexusLogin", await Err(Make(false, null).Item1, new("dirttown", 1, 2, "k", Later, 42)));
        Assert.Equal("err.archiveUnsafe", await Err(Make(true).Item1, new("dirttown", 1, 9, null, null, null)));
    }

    [Fact] public async Task ExpiresOverflowAndEmptyKey()
    {
        var link = NxmLink.TryParse("nxm://dirttown/mods/1/files/2?key=&expires=99999999999999999&user_id=42")!;
        Assert.Null(link.Key);
        using var s = new Sandbox();
        var (free, _) = Make(false);
        var e = await Assert.ThrowsAsync<UserException>(() => free.DownloadAsync(link, s.Dir));
        Assert.Equal("err.nxmExpired", e.Key);
    }

    [Fact] public async Task LogoutDuringLoginIsNotUndoneByLateAnswer()
    {
        var secrets = new MemorySecrets();
        var gated = new GatedHttp();
        var nexus = new NexusClient(new HttpClient(gated), new HttpClient(gated), secrets, "1");
        var login = nexus.LoginAsync("hemlig");
        nexus.Logout();
        gated.Release();
        await login;
        Assert.Null(secrets.Value);
        Assert.Null(nexus.User);
    }

    sealed class ThrowingSecrets : ISecretStore
    {
        public string? Value;
        public string? Load() => Value;
        public void Save(string? secret) => throw new IOException("låst");
    }

    [Fact] public void LogoutClearsStateEvenIfSecretSaveFails()
    {
        var secrets = new ThrowingSecrets { Value = "hemlig" };
        var http = new HttpClient(new FakeHttp(_ => new(HttpStatusCode.NotFound)));
        var nexus = new NexusClient(http, http, secrets, "1");
        Assert.True(nexus.HasKey);
        Assert.Throws<IOException>(nexus.Logout);
        Assert.False(nexus.HasKey);
        Assert.Null(nexus.User);
    }

    [Fact] public async Task LoginThatCannotSaveKeyIsNotApplied()
    {
        var secrets = new ThrowingSecrets();
        var http = new FakeHttp(r => FakeHttp.Json("""{"user_id":42,"name":"Test","is_premium":false}"""));
        var nexus = new NexusClient(new HttpClient(http), new HttpClient(http), secrets, "1");
        await Assert.ThrowsAsync<IOException>(() => nexus.LoginAsync("hemlig"));
        Assert.False(nexus.HasKey);
        Assert.Null(nexus.User);
    }

    sealed class GatedHttp : HttpMessageHandler
    {
        readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => _gate.TrySetResult();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken c)
        {
            await _gate.Task;
            c.ThrowIfCancellationRequested();
            return FakeHttp.Json("""{"user_id":42,"name":"Test","is_premium":false}""");
        }
    }

    [Fact] public async Task BadKeyIsNotSaved()
    {
        var secrets = new MemorySecrets();
        var http = new FakeHttp(_ => new(HttpStatusCode.Unauthorized));
        var nexus = new NexusClient(new HttpClient(http), new HttpClient(http), secrets, "1");
        Assert.Equal("err.nexusKey", (await Assert.ThrowsAsync<UserException>(() => nexus.LoginAsync("fel"))).Key);
        Assert.Null(secrets.Value);
    }

    [Fact] public async Task FollowsUpdateChain()
    {
        var (nexus, _) = Make(false);
        var update = await nexus.FindUpdateAsync(new ModOrigin("nexus", DateTimeOffset.UtcNow, 1, 2));
        Assert.Equal((5, "3"), (update!.Latest.Id, update.Latest.Version));
        Assert.Null(await nexus.FindUpdateAsync(new ModOrigin("nexus", DateTimeOffset.UtcNow, 1, 5)));
        Assert.Null(await nexus.FindUpdateAsync(new ModOrigin("file", DateTimeOffset.UtcNow)));
    }
}
