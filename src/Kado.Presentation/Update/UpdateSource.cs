namespace Kado.Presentation.Update;

public enum UpdateSourceKind
{
    /// <summary>GitHub のリリース（既定）。Atom フィードで確かめ、配布物の URL は規則で組み立てる。</summary>
    GitHub,

    /// <summary>社内の Web サーバーなどの latest.json（https のみ）。</summary>
    Manifest,

    /// <summary>共有フォルダなど（latest.json と exe を置く）。完全なパスだけ。</summary>
    Folder,
}

/// <summary>
/// 更新の確認先。空欄は GitHub、https は latest.json、それ以外は完全なパスのフォルダ。
/// http と相対パスは断る（<see cref="ArgumentException"/>。文言はそのまま画面に出せる）。
/// </summary>
public sealed record UpdateSource(UpdateSourceKind Kind, string Location)
{
    public const string DefaultOwner = "Yu5rin";
    public const string DefaultRepo = "Kado";
    public const string ManifestFileName = "latest.json";

    public static UpdateSource Default { get; } =
        new(UpdateSourceKind.GitHub, $"https://github.com/{DefaultOwner}/{DefaultRepo}");

    public static UpdateSource Parse(string? text)
    {
        var s = text?.Trim() ?? string.Empty;
        if (s.Length == 0) return Default;

        // 「://」を含むものは URL。file:// や ftp:// をフォルダとして扱わない
        if (s.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(s, UriKind.Absolute, out var uri))
                throw new ArgumentException($"確認先の URL を読めません：{s}");

            if (uri.Scheme == Uri.UriSchemeHttp)
                throw new ArgumentException("確認先には https の URL を指定してください（http は途中で書き換えられるおそれがあるため使えません）。");

            if (uri.Scheme != Uri.UriSchemeHttps)
                throw new ArgumentException($"確認先に使える URL は https だけです：{s}");

            var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) && segments.Length >= 2)
                return new UpdateSource(UpdateSourceKind.GitHub, $"https://github.com/{segments[0]}/{segments[1]}");

            if (uri.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                return new UpdateSource(UpdateSourceKind.Manifest, uri.AbsoluteUri);

            var builder = new UriBuilder(uri) { Path = uri.AbsolutePath.TrimEnd('/') + "/" + ManifestFileName };
            return new UpdateSource(UpdateSourceKind.Manifest, builder.Uri.AbsoluteUri);
        }

        if (!IsFullyQualifiedFolder(s))
            throw new ArgumentException($@"確認先のフォルダは、ドライブ名から始まるパスか \\server\share の形で指定してください：{s}");

        return new UpdateSource(UpdateSourceKind.Folder, s);
    }

    // テストは Linux でも動かすので、Windows の形（X:\ と \\server\share）は自分で見る
    private static bool IsFullyQualifiedFolder(string s)
    {
        if (s.StartsWith(@"\\", StringComparison.Ordinal)) return s.Length > 2 && s[2] is not '\\' and not '/';
        if (s.Length >= 3 && char.IsAsciiLetter(s[0]) && s[1] == ':' && s[2] is '\\' or '/') return true;

        return Path.IsPathFullyQualified(s);
    }

    public string AtomUrl => $"{Location}/releases.atom";

    /// <summary>「配布元を開く」の行き先。</summary>
    public string PageUrl => Kind switch
    {
        UpdateSourceKind.GitHub => $"{Location}/releases/latest",
        UpdateSourceKind.Manifest => new Uri(new Uri(Location), ".").AbsoluteUri,
        _ => Location,
    };

    /// <summary>配布物の名前。<b>配った版の更新がこの名前を当てにする</b>ので変えない（release.yml と合わせる）。</summary>
    public static string AssetFileName(UpdateVersion version) => $"Kado-{version}-win-x64.exe";
}
