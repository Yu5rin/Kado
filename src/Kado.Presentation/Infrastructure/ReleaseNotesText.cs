using System.Text.RegularExpressions;

namespace Kado.Presentation.Infrastructure;

/// <summary>
/// リリースの本文（Markdown）を、更新の窓で読める文字にする。
/// <para>
/// 窓は Markdown を解釈しないので、そのままだと「##」や表の「|」が並ぶ。ダウンロードの節
/// （ファイルと SHA256 の表）は窓では要らないので落とす。
/// </para>
/// </summary>
public static class ReleaseNotesText
{
    public static string Plain(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);

        var lines = new List<string>();
        var skipping = false;

        foreach (var raw in markdown.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.TrimEnd();

            if (line.StartsWith("## ", StringComparison.Ordinal)) skipping = line.Contains("ダウンロード", StringComparison.Ordinal);
            if (skipping || line.StartsWith('|') || line.StartsWith("インストールと更新の方法は", StringComparison.Ordinal)) continue;

            line = Regex.Replace(line, @"^#{1,6}\s+", string.Empty);
            line = Regex.Replace(line, @"\[([^\]]+)\]\([^)]*\)", "$1");
            line = Regex.Replace(line, @"\*\*([^*]+)\*\*", "$1");

            // 空行は続けて出さない
            if (line.Length == 0 && (lines.Count == 0 || lines[^1].Length == 0)) continue;

            lines.Add(line);
        }

        return string.Join("\n", lines).Trim();
    }
}
