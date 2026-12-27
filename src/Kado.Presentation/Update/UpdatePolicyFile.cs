using System.Text.Json;

namespace Kado.Presentation.Update;

/// <summary>
/// 管理者が exe の横に置く Kado.update.json。ここで決めた項目は、利用者の設定より優先する。
/// 例：{ "source": "\\\\fileserver\\tools\\Kado", "checkOnStartup": true }。止めるときは { "disabled": true }。
/// </summary>
public sealed record UpdatePolicy(string? Source, bool? CheckOnStartup, bool Disabled)
{
    public const string FileName = "Kado.update.json";

    public static UpdatePolicy? Load(string exeDirectory)
    {
        var path = Path.Combine(exeDirectory, FileName);
        if (!File.Exists(path)) return null;

        try
        {
            using var document = JsonDocument.Parse(
                File.ReadAllText(path),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = document.RootElement;

            // { … } でないもの・型の違う値は書き間違い。意図しない確認先へ行かないよう止める
            if (root.ValueKind != JsonValueKind.Object) return Broken;

            string? source = null;
            bool? check = null;
            var disabled = false;

            foreach (var property in root.EnumerateObject())
            {
                var value = property.Value;
                var isBool = value.ValueKind is JsonValueKind.True or JsonValueKind.False;

                switch (property.Name)
                {
                    case "source" when value.ValueKind == JsonValueKind.String: source = value.GetString(); break;
                    case "checkOnStartup" when isBool: check = value.GetBoolean(); break;
                    case "disabled" when isBool: disabled = value.GetBoolean(); break;
                    case "source" or "checkOnStartup" or "disabled": return Broken;
                }
            }

            return new UpdatePolicy(source, check, disabled);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return Broken;
        }
    }

    private static UpdatePolicy Broken => new(null, false, true);
}
