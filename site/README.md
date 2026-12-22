# 公開用のページ

Google の OAuth 同意画面を**本番**に切り替えるには、ホームページ URL と
プライバシーポリシー URL が要る。その2枚。

外部の本番モードに切り替えるとき、Google は次を求める。

> Valid app name, support email, homepage url, and privacy policy url are
> required for switching the app to external production mode.

「ブランディングの欄を空にしておけばよい」は**誤り**。空だと公開できない。

## 置き場所

**このリポジトリでは公開しない。** 要件書・モックなど開発の資料と、公開するページを
分けるため。公開用の別リポジトリに、この2枚だけを置く。

```
Yu5rin/kado-site   ← 公開。ここに index.html と privacy.html
Yu5rin/Kado        ← アプリ本体。中身はそのまま
```

その後の手順。

1. 別リポジトリの Settings → Pages で、ブランチを `main` / フォルダーを `/ (root)` にする
2. `https://yu5rin.github.io/kado-site/` が開けることを確認する
3. [Search Console](https://search.google.com/search-console) で `yu5rin.github.io` の
   所有確認を済ませる
4. Google Cloud の[ブランディング](https://console.cloud.google.com/auth/branding)に入れる
   - アプリケーションのホームページ … `https://yu5rin.github.io/kado-site/`
   - プライバシーポリシー リンク … `https://yu5rin.github.io/kado-site/privacy.html`
   - 承認済みドメイン … `yu5rin.github.io`
5. 保存してから[対象](https://console.cloud.google.com/auth/audience)で「アプリを公開」

## 改名したときに一緒に直すもの

公開用リポジトリの名前を変えると、GitHub Pages の URL も変わる。次の3つが
**同じ URL を指していないと、Google の同意画面が成り立たない**。

1. リポジトリ名（`Yu5rin/kado-site`）
2. [ブランディング](https://console.cloud.google.com/auth/branding)のホームページ URL と
   プライバシーポリシー URL
3. [Search Console](https://search.google.com/search-console) の所有確認

3 は見落としやすい。所有確認は**URL の前方一致（プレフィックス）ごと**に取るので、
`.../slideinacalendar-site/` で取った確認は `.../kado-site/` には効かない。改名したら
新しい URL をプロパティとして追加し、確認を取り直すこと。確認用のファイル
（`googlebb0482883758bfcb.html`）はリポジトリごと移るので消さない。Google が別の
ファイルを求めてきたら、それも並べて置いておけばよい。

## 中身について

プライバシーポリシーは実装に合わせて書いてある。書いてあることと動きが食い違うと
まずいので、データの扱いを変えたらこちらも直す。

- データは端末内に保存する。同期するときは利用者自身の Google アカウントとも送受信する
- 作者のサーバーは無く、予定やタスクの中身を作者や第三者へ送らない
- 通信先は Google の API のほか、更新の確認と取得（GitHub）、実働日データの配信元
- 解析・広告・トラッキングは入れない
- トークンは OS の仕組み（Windows では DPAPI）で保護する

要求するスコープと用途の対応も載せてある（要件書 6.1）。
