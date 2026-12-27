using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Kado.Presentation.Infrastructure;

namespace Kado.Presentation.Update;

/// <summary>確認でわかった、配られている版。</summary>
/// <param name="Version">版。</param>
/// <param name="DownloadUrl">exe の場所（https の URL か、フォルダの中のフルパス）。</param>
/// <param name="Sha256">照合値（小文字の16進64桁）。GitHub では照合値ファイルを取るまで null。</param>
/// <param name="Notes">更新内容（あれば）。</param>
/// <param name="PageUrl">利用者に案内するページやフォルダ。</param>
public sealed record UpdateRelease(
    UpdateVersion Version, string DownloadUrl, string? Sha256, string? Notes, string PageUrl)
{
    /// <summary>GitHub の照合値ファイルの場所。latest.json では null。</summary>
    public string? ChecksumUrl { get; init; }
}

/// <summary>更新の確認のうち、通信を含まない読み取り。</summary>
public static partial class UpdateFeed
{
    private const string NotAtom =
        "確認先から返ってきた内容が Atom フィードではありません（社内の認証ページなどが返っている可能性があります）。";

    /// <summary>
    /// Atom フィードから、読める正式版のうち最大のものを選ぶ（並び順に頼らない）。
    /// 正式版が無ければ null。フィードでない応答は <see cref="FormatException"/>（「最新です」と取り違えない）。
    /// </summary>
    public static UpdateRelease? FromAtom(string xml, UpdateSource source)
    {
        XDocument document;
        try
        {
            document = XDocument.Parse(xml);
        }
        catch (XmlException ex)
        {
            throw new FormatException(NotAtom, ex);
        }

        XNamespace atom = "http://www.w3.org/2005/Atom";
        if (document.Root is not { } root || root.Name != atom + "feed") throw new FormatException(NotAtom);

        (string Tag, UpdateVersion Version, string? Content)? best = null;

        foreach (var entry in root.Elements(atom + "entry"))
        {
            foreach (var link in entry.Elements(atom + "link"))
            {
                var match = TagInUrl().Match(link.Attribute("href")?.Value ?? string.Empty);
                if (!match.Success) continue;

                var tag = Uri.UnescapeDataString(match.Groups[1].Value);
                if (UpdateVersion.TryParse(tag, out var version) && (best is null || version > best.Value.Version))
                {
                    best = (tag, version, entry.Element(atom + "content")?.Value);
                }
            }
        }

        if (best is not { } found) return null;

        var url = $"{source.Location}/releases/download/{Uri.EscapeDataString(found.Tag)}/" +
                  Uri.EscapeDataString(UpdateSource.AssetFileName(found.Version));

        return new UpdateRelease(
            found.Version, url, null, NotesFromHtml(found.Content),
            $"{source.Location}/releases/tag/{Uri.EscapeDataString(found.Tag)}")
        {
            ChecksumUrl = url + ".sha256",
        };
    }

    /// <summary>Atom の本文（HTML）から、変更点だけを読める文字にする。無ければ null。</summary>
    private static string? NotesFromHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;

        var text = Regex.Replace(html, @"<table[\s\S]*?</table>", string.Empty);
        text = Regex.Replace(text, @"<h2[^>]*>\s*ダウンロード[\s\S]*", string.Empty);
        text = Regex.Replace(text, @"<li[^>]*>", "- ");
        text = Regex.Replace(text, @"</(h[1-6]|p|ul|ol)>", "\n\n");
        text = WebUtility.HtmlDecode(Regex.Replace(text, @"<[^>]+>", string.Empty));
        text = ReleaseNotesText.Plain(Regex.Replace(text, @"\n{3,}", "\n\n"));

        return text.Length == 0 ? null : text.Length > 4000 ? text[..4000] + "…" : text;
    }

    /// <summary>照合値ファイルを読む（「値」だけでも「値  ファイル名」でもよい）。</summary>
    public static string? ParseChecksum(string text, string fileName)
    {
        ArgumentNullException.ThrowIfNull(text);

        foreach (var raw in text.Split('\n'))
        {
            // メモ帳で保存すると付く BOM は Trim では落ちない
            var match = ChecksumLine().Match(raw.Trim().TrimStart('\uFEFF').Trim());
            if (!match.Success) continue;

            var name = match.Groups[2].Value.TrimStart('*').Trim();
            if (name.Length == 0 || name.Equals(fileName, StringComparison.OrdinalIgnoreCase))
                return match.Groups[1].Value.ToLowerInvariant();
        }

        return null;
    }

    /// <summary>
    /// latest.json（{ "version", "file", "sha256", "notes" }）を読む。file は同じ場所のファイル名だけ
    /// （確認先を書き換えられても、よその配布物を入れられないようにする）。
    /// </summary>
    public static UpdateRelease FromManifest(string json, UpdateSource source)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new FormatException("latest.json の中身が { … } の形ではありません。");

        string? Text(string name) =>
            root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

        if (!UpdateVersion.TryParse(Text("version"), out var version))
            throw new FormatException("latest.json の version を版として読めません。");

        var file = Text("file") ?? UpdateSource.AssetFileName(version);
        if (file.Length == 0 || file.IndexOfAny(['/', '\\', ':']) >= 0 || file.Contains("..", StringComparison.Ordinal))
            throw new FormatException("latest.json の file には、同じ場所にあるファイルの名前だけを書いてください。");

        var sha = Text("sha256")?.Trim().ToLowerInvariant();
        if (sha is null || !Sha256Hex().IsMatch(sha))
            throw new FormatException("latest.json に正しい sha256（64桁の16進）がありません。");

        var url = source.Kind == UpdateSourceKind.Folder
            ? Path.Combine(source.Location, file)
            : new Uri(new Uri(source.Location), Uri.EscapeDataString(file)).AbsoluteUri;

        var notes = Text("notes");

        return new UpdateRelease(version, url, sha, string.IsNullOrWhiteSpace(notes) ? null : notes, source.PageUrl);
    }

    [GeneratedRegex(@"/releases/tag/([^/?#]+)$")]
    private static partial Regex TagInUrl();

    [GeneratedRegex(@"^([0-9a-fA-F]{64})(?:\s+(.*))?$")]
    private static partial Regex ChecksumLine();

    [GeneratedRegex(@"^[0-9a-f]{64}$")]
    private static partial Regex Sha256Hex();
}
