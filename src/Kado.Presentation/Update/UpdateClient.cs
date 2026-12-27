using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Kado.Presentation.Update;

public enum UpdateStatus
{
    UpToDate,
    Available,

    /// <summary>新しい版はあるが、照合値がまだそろっていない（リリースの添付の途中など）。</summary>
    Preparing,

    /// <summary>管理者の設定で止めている。</summary>
    Disabled,

    Error,
}

public sealed record UpdateCheck(UpdateStatus Status, UpdateRelease? Release = null, string? Message = null)
{
    public string PageUrl { get; init; } = string.Empty;
}

/// <summary>
/// 更新の確認と、ダウンロードして照合するところまで。入れ替えは App の側。
/// 通信は差し替えられる（テストは実際の確認先へつながない）。
/// </summary>
public sealed class UpdateClient(HttpClient http, UpdateVersion current, Action<string>? log = null)
{
    private const long MaxBytes = 500L * 1024 * 1024;

    private readonly Action<string> _log = log ?? (_ => { });

    public UpdateVersion Current => current;

    /// <summary>確認全体の上限。</summary>
    public TimeSpan CheckTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>ダウンロードで、1バイトも届かないまま待つ上限。遅くても進んでいれば止めない。</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <param name="userSource">利用者の設定の確認先。</param>
    /// <param name="policy">管理者の設定。こちらが優先。</param>
    public async Task<UpdateCheck> CheckAsync(
        string? userSource, UpdatePolicy? policy, CancellationToken cancellationToken = default)
    {
        if (policy?.Disabled == true)
        {
            return new UpdateCheck(
                UpdateStatus.Disabled,
                Message: $"管理者の設定（{UpdatePolicy.FileName}）で更新が止められているか、設定ファイルを読めません。");
        }

        UpdateSource source;
        try
        {
            source = UpdateSource.Parse(policy?.Source ?? userSource);
        }
        catch (ArgumentException ex)
        {
            return new UpdateCheck(UpdateStatus.Error, Message: ex.Message);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CheckTimeout);

        try
        {
            var release = await FetchLatestAsync(source, timeout.Token).ConfigureAwait(false);

            if (release is null || release.Version <= current)
            {
                _log($"更新の確認: 最新（いま {current}、確認先 {source.Location}）");
                return new UpdateCheck(UpdateStatus.UpToDate) { PageUrl = source.PageUrl };
            }

            if (release.Sha256 is null)
            {
                var sha = await FetchChecksumAsync(release, timeout.Token).ConfigureAwait(false);
                if (sha is null)
                {
                    _log($"更新の確認: {release.Version} の照合値がまだそろっていない");
                    return new UpdateCheck(UpdateStatus.Preparing) { PageUrl = source.PageUrl };
                }

                release = release with { Sha256 = sha };
            }

            _log($"更新の確認: 新しい版 {release.Version} がある（確認先 {source.Location}）");
            return new UpdateCheck(UpdateStatus.Available, release) { PageUrl = release.PageUrl };
        }
        catch (Exception ex) when (IsExpected(ex) && !cancellationToken.IsCancellationRequested)
        {
            _log($"更新の確認に失敗: {ex.GetType().Name}: {ex.Message}");
            return new UpdateCheck(UpdateStatus.Error, Message: Describe(ex, source)) { PageUrl = source.PageUrl };
        }
    }

    private async Task<UpdateRelease?> FetchLatestAsync(UpdateSource source, CancellationToken token)
    {
        switch (source.Kind)
        {
            case UpdateSourceKind.GitHub:
                return UpdateFeed.FromAtom(await GetStringAsync(source.AtomUrl, token).ConfigureAwait(false), source);

            case UpdateSourceKind.Manifest:
                return UpdateFeed.FromManifest(await GetStringAsync(source.Location, token).ConfigureAwait(false), source);

            default:
                // つながらない共有フォルダは開くところで長く止まる（非同期にならない）ので、別のスレッドで読む
                var path = Path.Combine(source.Location, UpdateSource.ManifestFileName);
                var text = await Task.Run(() => File.ReadAllTextAsync(path, token), token).WaitAsync(token).ConfigureAwait(false);
                return UpdateFeed.FromManifest(text, source);
        }
    }

    private async Task<string?> FetchChecksumAsync(UpdateRelease release, CancellationToken token)
    {
        if (release.ChecksumUrl is null) return null;

        try
        {
            var text = await GetStringAsync(release.ChecksumUrl, token).ConfigureAwait(false);
            return UpdateFeed.ParseChecksum(text, UpdateSource.AssetFileName(release.Version));
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<string> GetStringAsync(string url, CancellationToken token)
    {
        using var response = await http.GetAsync(url, token).ConfigureAwait(false);
        EnsureSuccess(response);
        return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}", null, response.StatusCode);
        }
    }

    /// <summary>
    /// 配布物を作業フォルダーへ持ってきて、SHA256 を照合する。合わなければ消して例外にする。
    /// </summary>
    public async Task<string> DownloadAsync(
        UpdateRelease release, string workDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (release.Sha256 is not { Length: 64 } expected)
            throw new InvalidOperationException("照合値（SHA256）が無いため、更新を中止しました。");

        Directory.CreateDirectory(workDirectory);
        var path = Path.Combine(workDirectory, UpdateSource.AssetFileName(release.Version));

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(StallTimeout);

        try
        {
            if (release.DownloadUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                using var response = await http
                    .GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, stall.Token)
                    .ConfigureAwait(false);
                EnsureSuccess(response);

                await using var body = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
                await CopyAsync(body, path, stall).ConfigureAwait(false);
            }
            else
            {
                // 共有フォルダからの写しも、止まったら打ち切る。同期で待つ呼び出しがあるので別のスレッドで
                await Task.Run(async () =>
                {
                    await using var body = File.OpenRead(release.DownloadUrl);
                    await CopyAsync(body, path, stall).ConfigureAwait(false);
                }, stall.Token).WaitAsync(stall.Token).ConfigureAwait(false);
            }

            string actual;
            await using (var file = File.OpenRead(path))
            {
                actual = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
            }

            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                _log($"更新の照合: 一致しない（期待 {expected}、実際 {actual}）");
                throw new InvalidOperationException("ダウンロードしたファイルの照合値（SHA256）が一致しません。更新を中止しました。");
            }

            _log("更新の照合: SHA256 が一致した");
            return path;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryDelete(path);
            throw new InvalidOperationException($"データが{(int)StallTimeout.TotalSeconds}秒間届かないため、中止しました。");
        }
        catch (Exception ex)
        {
            TryDelete(path);
            _log($"更新のダウンロードに失敗: {ex.GetType().Name}: {ex.Message}");
            if (ex is HttpRequestException or IOException or UnauthorizedAccessException)
                throw new InvalidOperationException(Describe(ex, null), ex);
            throw;
        }
    }

    private async Task CopyAsync(Stream body, string path, CancellationTokenSource stall)
    {
        await using var target = File.Create(path);
        var buffer = new byte[81920];
        long total = 0;
        int read;

        while ((read = await body.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
        {
            stall.CancelAfter(StallTimeout);
            total += read;
            if (total > MaxBytes) throw new IOException("配布物が大きすぎます。");

            await target.WriteAsync(buffer.AsMemory(0, read), stall.Token).ConfigureAwait(false);
        }
    }

    private static bool IsExpected(Exception ex) =>
        ex is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException
            or FormatException or JsonException;

    private static string Describe(Exception ex, UpdateSource? source) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.ProxyAuthenticationRequired } =>
            "プロキシの認証に失敗しました。社内のプロキシの設定を確かめてください。",
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } =>
            "確認先が見つかりません（404）。設定の「確認先」を確かめてください。",
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests } =>
            "確認先へのアクセスが拒否されました。時間をおいて試してください。",
        HttpRequestException { StatusCode: { } code } => $"サーバーが HTTP {(int)code} を返しました。",
        HttpRequestException => "確認先に接続できません。ネットワークやプロキシの設定を確かめてください。",
        OperationCanceledException => "確認先から応答がありません（タイムアウト）。ネットワークやプロキシの設定を確かめてください。",
        IOException or UnauthorizedAccessException when source?.Kind == UpdateSourceKind.Folder =>
            $"共有フォルダを読めません：{ex.Message}",
        IOException or UnauthorizedAccessException => $"ファイルを扱えませんでした：{ex.Message}",
        _ => $"確認先の内容を読めません：{ex.Message}",
    };

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
