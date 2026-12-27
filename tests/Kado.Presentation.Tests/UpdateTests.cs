using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Kado.Presentation.Update;

namespace Kado.Presentation.Tests;

public sealed class UpdateTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("kado-update-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static readonly byte[] Exe = Encoding.ASCII.GetBytes("MZ new version");
    private static readonly string Sha = Convert.ToHexString(SHA256.HashData(Exe)).ToLowerInvariant();

    [Theory]
    [InlineData("v1.10.0", "1.9.0", true)]
    [InlineData("1.3.7.0", "1.3.7", false)]
    [InlineData("2.0.0", "1.99.99", true)]
    public void 版は数値で比べる(string a, string b, bool newer)
    {
        Assert.True(UpdateVersion.TryParse(a, out var x) && UpdateVersion.TryParse(b, out var y) && x > y == newer);
    }

    [Theory]
    [InlineData("v1.4.0-beta")]
    [InlineData("1")]
    [InlineData("")]
    public void 正式版でない版は読まない(string text) => Assert.False(UpdateVersion.TryParse(text, out _));

    [Theory]
    [InlineData("", UpdateSourceKind.GitHub)]
    [InlineData("https://github.com/Yu5rin/Kado", UpdateSourceKind.GitHub)]
    [InlineData("https://intra.example.com/kado", UpdateSourceKind.Manifest)]
    [InlineData(@"\\server\tools\Kado", UpdateSourceKind.Folder)]
    [InlineData(@"C:\tools\Kado", UpdateSourceKind.Folder)]
    public void 確認先を解釈する(string text, UpdateSourceKind kind) => Assert.Equal(kind, UpdateSource.Parse(text).Kind);

    [Theory]
    [InlineData("http://intra.example.com/latest.json")]
    [InlineData("file://server/share")]
    [InlineData(@"tools\Kado")]
    public void 使えない確認先は断る(string text) => Assert.Throws<ArgumentException>(() => UpdateSource.Parse(text));

    private static string Atom(params string[] tags) =>
        "<feed xmlns=\"http://www.w3.org/2005/Atom\">" + string.Concat(tags.Select(t =>
            $"<entry><link href=\"https://github.com/Yu5rin/Kado/releases/tag/{t}\"/>" +
            "<content type=\"html\">&lt;h2&gt;変更点&lt;/h2&gt;&lt;ul&gt;&lt;li&gt;直した&lt;/li&gt;&lt;/ul&gt;" +
            "&lt;h2&gt;ダウンロード&lt;/h2&gt;&lt;table&gt;&lt;tr&gt;&lt;td&gt;x&lt;/td&gt;&lt;/tr&gt;&lt;/table&gt;</content></entry>")) +
        "</feed>";

    [Fact]
    public void Atomは並びに頼らず最大の版を選び_URLを組み立てる()
    {
        var release = UpdateFeed.FromAtom(Atom("v1.9.0", "v1.10.0", "v2.0.0-beta"), UpdateSource.Default)!;

        Assert.Equal("1.10.0", release.Version.ToString());
        Assert.Equal("https://github.com/Yu5rin/Kado/releases/download/v1.10.0/Kado-1.10.0-win-x64.exe", release.DownloadUrl);
        Assert.Equal(release.DownloadUrl + ".sha256", release.ChecksumUrl);
        Assert.Equal("変更点\n\n- 直した", release.Notes);
    }

    [Theory]
    [InlineData("<html><body>社内の認証</body></html>")]
    [InlineData("これは XML ではない")]
    public void Atomでない応答は失敗にする(string body) =>
        Assert.Throws<FormatException>(() => UpdateFeed.FromAtom(body, UpdateSource.Default));

    [Theory]
    [InlineData("{0}")]
    [InlineData("{0}  Kado-1.4.0-win-x64.exe\n")]
    [InlineData("\uFEFF{0} *Kado-1.4.0-win-x64.exe\r\n")]
    public void 照合値ファイルを読む(string format) =>
        Assert.Equal(Sha, UpdateFeed.ParseChecksum(string.Format(format, Sha), "Kado-1.4.0-win-x64.exe"));

    [Fact]
    public void 別のファイルの照合値は使わない() =>
        Assert.Null(UpdateFeed.ParseChecksum($"{Sha}  other.exe", "Kado-1.4.0-win-x64.exe"));

    [Theory]
    [InlineData("../evil.exe")]
    [InlineData("https://example.com/evil.exe")]
    public void latestのfileは同じ場所の名前だけ(string file) => Assert.Throws<FormatException>(() => UpdateFeed.FromManifest(
        $"{{\"version\":\"1.4.0\",\"file\":\"{file}\",\"sha256\":\"{Sha}\"}}", UpdateSource.Parse("https://intra.example.com/kado/")));

    [Fact]
    public void 管理者の設定が壊れていれば更新を止める()
    {
        Assert.Null(UpdatePolicy.Load(_dir));

        foreach (var broken in new[] { "{", "[]", "{\"disabled\":\"true\"}" })
        {
            File.WriteAllText(Path.Combine(_dir, UpdatePolicy.FileName), broken);
            Assert.True(UpdatePolicy.Load(_dir)!.Disabled, broken);
        }

        File.WriteAllText(Path.Combine(_dir, UpdatePolicy.FileName), "{ // 社内\n \"source\": \"C:\\\\kado\", }");
        Assert.Equal(new UpdatePolicy(@"C:\kado", null, false), UpdatePolicy.Load(_dir));
    }

    private sealed class Stub(Func<string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(answer(request.RequestUri!.AbsoluteUri));
    }

    private static UpdateClient Client(Func<string, HttpResponseMessage> answer) =>
        new(new HttpClient(new Stub(answer)), new UpdateVersion(1, 3, 7));

    private static HttpResponseMessage Ok(string text) => new() { Content = new StringContent(text) };

    [Fact]
    public async Task 照合値がそろうまでは準備中()
    {
        var client = Client(url => url.EndsWith(".atom", StringComparison.Ordinal)
            ? Ok(Atom("v1.4.0"))
            : new HttpResponseMessage(HttpStatusCode.NotFound));

        Assert.Equal(UpdateStatus.Preparing, (await client.CheckAsync("", null)).Status);
    }

    [Theory]
    [InlineData("v1.3.7", UpdateStatus.UpToDate)]
    [InlineData("v1.3.6", UpdateStatus.UpToDate)]
    [InlineData("v1.4.0", UpdateStatus.Available)]
    public async Task 同じ版や古い版は入れない(string tag, UpdateStatus expected)
    {
        var client = Client(url => Ok(url.EndsWith(".atom", StringComparison.Ordinal) ? Atom(tag) : Sha));

        Assert.Equal(expected, (await client.CheckAsync("", null)).Status);
    }

    [Fact]
    public async Task 通信の失敗は理由つきのエラーになる()
    {
        var check = await Client(_ => new HttpResponseMessage(HttpStatusCode.ProxyAuthenticationRequired)).CheckAsync("", null);

        Assert.Equal(UpdateStatus.Error, check.Status);
        Assert.Contains("プロキシ", check.Message!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 止められていれば通信しない()
    {
        var client = Client(_ => throw new InvalidOperationException("通信してはいけない"));

        Assert.Equal(UpdateStatus.Disabled, (await client.CheckAsync("", new UpdatePolicy(null, null, true))).Status);
    }

    private string Folder(byte[] content, string sha)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "share")).FullName;
        File.WriteAllBytes(Path.Combine(folder, "Kado-1.4.0-win-x64.exe"), content);
        File.WriteAllText(Path.Combine(folder, "latest.json"),
            $"{{\"version\":\"1.4.0\",\"file\":\"Kado-1.4.0-win-x64.exe\",\"sha256\":\"{sha}\",\"notes\":\"直した\"}}");
        return folder;
    }

    [Fact]
    public async Task 共有フォルダから持ってきて照合する()
    {
        var client = Client(_ => throw new InvalidOperationException());
        var check = await client.CheckAsync(Folder(Exe, Sha), null);

        var path = await client.DownloadAsync(check.Release!, Path.Combine(_dir, "work"));

        Assert.Equal(Exe, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task 照合値が合わなければ消して失敗にする()
    {
        var client = Client(_ => throw new InvalidOperationException());
        var check = await client.CheckAsync(Folder("MZ tampered"u8.ToArray(), Sha), null);
        var work = Path.Combine(_dir, "work");

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.DownloadAsync(check.Release!, work));

        Assert.Empty(Directory.GetFiles(work));
    }

    [Fact]
    public void 配布物の名前はリリースの手順と同じ()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Kado.sln"))) root = root.Parent;

        var yml = File.ReadAllText(Path.Combine(root!.FullName, ".github", "workflows", "release.yml"));

        Assert.Contains("$exe = \"Kado-${{ steps.version.outputs.value }}-win-x64.exe\"", yml, StringComparison.Ordinal);
        Assert.Contains("\"$exe.sha256\" latest.json", yml, StringComparison.Ordinal);
        Assert.Equal("Kado-1.4.0-win-x64.exe", UpdateSource.AssetFileName(new UpdateVersion(1, 4, 0)));
    }
}
