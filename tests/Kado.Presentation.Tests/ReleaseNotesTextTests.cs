using Kado.Presentation.Infrastructure;

namespace Kado.Presentation.Tests;

public class ReleaseNotesTextTests
{
    [Fact]
    public void 見出しの記号と表とダウンロードの節を落とす()
    {
        var body = "## 変更点\r\n\r\n- 直しました\r\n\r\n### 画面\r\n\r\n- **太字**の項目\r\n\r\n"
            + "## ダウンロード\r\n\r\n| ファイル | SHA256 |\r\n|---|---|\r\n| a.exe | x |\r\n\r\n"
            + "インストールと更新の方法は [README](https://example.com) をご覧ください。";

        Assert.Equal("変更点\n\n- 直しました\n\n画面\n\n- 太字の項目", ReleaseNotesText.Plain(body));
    }
}
