---
name: Kado
description: 机の端の手帳のように、画面の端で静かに待ち、開けば今日の用が分かる
colors:
  ground: "#FBFBFC"
  paper: "#FFFFFF"
  sunken: "#F1F2F5"
  rule: "#E2E4EA"
  rule-strong: "#C8CCD6"
  control-border: "#8A92A8"
  ink: "#1C2029"
  ink-2: "#454B59"
  ink-3: "#545B6A"
  ai: "#27528F"
  ai-soft: "#E8EEF7"
  on-ai: "#FFFFFF"
  sunday: "#B03A34"
  saturday: "#2F5F96"
  off-day: "#D6DAE3"
  green: "#2A7052"
  amber: "#925518"
  now-line: "#C4372F"
  dark-ground: "#1A1D24"
  dark-paper: "#20242C"
  dark-ink: "#E6E9EF"
  dark-ink-2: "#C3CAD5"
  dark-ink-3: "#9FA8B6"
  dark-ai: "#7AA5DF"
  dark-off-day: "#363B42"
  night-ground: "#363B40"
  night-paper: "#3E4348"
  night-ink: "#DDE2E8"
  night-ink-2: "#CED5DD"
  night-ink-3: "#A7AFBA"
  night-ai: "#6DC1E7"
  night-off-day: "#1C1E20"
typography:
  heading:
    fontFamily: "Yu Gothic UI, Segoe UI, Meiryo UI"
    fontSize: "20px"
  subheading:
    fontFamily: "Yu Gothic UI, Segoe UI, Meiryo UI"
    fontSize: "16px"
    lineHeight: "22px"
  body:
    fontFamily: "Yu Gothic UI, Segoe UI, Meiryo UI"
    fontSize: "13px"
    lineHeight: "18px"
  caption:
    fontFamily: "Yu Gothic UI, Segoe UI, Meiryo UI"
    fontSize: "12px"
    lineHeight: "16px"
  micro:
    fontFamily: "Yu Gothic UI, Segoe UI, Meiryo UI"
    fontSize: "11px"
    lineHeight: "15px"
rounded:
  chip: "3px"
  control: "5px"
  popup: "8px"
spacing:
  xs: "3px"
  sm: "6px"
  md: "8px"
  lg: "14px"
components:
  button-primary:
    backgroundColor: "{colors.ai}"
    textColor: "{colors.on-ai}"
    rounded: "{rounded.control}"
    height: "28px"
    padding: "0 16px"
  button-ghost:
    textColor: "{colors.ink-2}"
    rounded: "{rounded.control}"
    height: "28px"
    padding: "0 11px"
  button-ghost-hover:
    backgroundColor: "{colors.ai-soft}"
    textColor: "{colors.ai}"
  button-icon:
    textColor: "{colors.ink-2}"
    rounded: "{rounded.control}"
    size: "28px"
  segment-selected:
    backgroundColor: "{colors.ai}"
    textColor: "{colors.on-ai}"
    height: "28px"
    padding: "0 13px"
  field:
    textColor: "{colors.ink}"
    rounded: "{rounded.control}"
    height: "28px"
    padding: "0 9px"
  event-chip:
    backgroundColor: "{colors.ai-soft}"
    textColor: "{colors.ink}"
    rounded: "{rounded.chip}"
    padding: "1px 5px"
---

# Design System: Kado

## Overview

**Creative North Star: 「机の端の手帳」**

Kado は画面の端で静かに待ち、開けば今日の用が分かる道具です。紙の手帳と同じで、主役は書いてある予定と日付であり、道具そのものは目立ちません。白い紙面、細い罫線、藍色の1色の差し色で組み立てます。

手帳は1ページに多くを書けます。Kado も情報量を削らず、幅が足りないときは部品を順に畳んで、日付と予定を残します。飾りの絵や絵文字は置かず、印は線のアイコンだけです。余白の大きいカードを並べる形も使いません。

**Key Characteristics:**
- 面の濃淡と罫線で区切る。影は浮き出るものだけ
- 差し色は藍の1色。曜日の赤と青、節目の色は意味を持つときだけ使う
- 日付・時刻・日数は等幅数字
- 明・暗・夜の3配色

## Colors

白い紙に墨と藍、という落ち着いた組み合わせです。3つの配色は同じ名前の色を持ち、値だけを差し替えます（定義は `src/Kado.App/Themes/` の `Light`・`Dark`・`Night`）。

### Primary
- **藍（ai）**：選んでいるもの、押す主な操作、今日の丸、焦点の輪。淡い藍（ai-soft）は予定の帯やホバーの面。

### Neutral
- **紙（paper）と地（ground）**：内容を置く面と、その外側。
- **くぼみ（sunken）**：行のホバー、無効な欄。
- **墨の3段（ink、ink-2、ink-3）**：本文、節の見出しや操作の文字、添え書きの順。完了した項目の文字は ink-3 と同じ色で、取り消し線を足す。
- **罫（rule、rule-strong）**：区切り線。入力欄とチェックボックスの枠は control-border。

### 意味を持つ色
- **曜日**：日曜・祝日は sunday、土曜は saturday。
- **稼働と休業**：稼働日は paper、休業日は off-day の面。
- **節目**：SPEC・GO・S・M の4種は、淡い面と濃い文字の組（Milestone の各色）。
- **今の時刻**：now-line の線。

### Named Rules
**意味のある色だけのルール。** 色は「選んでいる」「曜日」「稼働か休業か」「節目」「期限の状態」を伝えるときにだけ使う。飾りには使わない。

**4.5対1のルール。** 文字は、置かれる面の上で 4.5:1 以上。休業日の面の上の ink-3 も含む。図形と入力欄の枠は 3:1 以上。`ThemeDesignTests` が一部を見張る。

## Typography

**Body Font:** Yu Gothic UI（次に Segoe UI、Meiryo UI）

Windows の標準の書体です。字の個性ではなく、小さくても読めることを選びます。窓の根で `TextFormattingMode="Display"` を指定します。

### Hierarchy
- **Heading**（20px）：画面の主見出し（上の帯の年月）。
- **Subheading**（16px / 22）：日付の数字、ダイアログの見出し。
- **Body**（13px / 18）：予定の題名、入力欄、一覧の行。強調は SemiBold。
- **Caption**（12px / 16、ink-3）：曜日、補助の説明。節の見出しは ink-2 の SemiBold。
- **Micro**（11px / 15）：祝日名、終日の見出し、通し番号。これより小さくしない。

### Named Rules
**等幅数字のルール。** 日付・時刻・日数は `Typography.NumeralAlignment="Tabular"` で桁をそろえる。

**Medium を使わないルール。** 太さは Normal と SemiBold。

## Layout

左（ミニ月暦とカレンダー一覧、既定 216px、160〜480）、中央（一覧・年・月・週・日、最小 360px）、右（選んだ日の予定とタスク、既定 296px、200〜640）の3つの区画です。区画は個別に閉じられ、窓は 280×520 まで縮みます。画面の左右の端に寄せて、スライドまたは固定で使えます。

幅が足りないときは、ツールバーの部品を順に畳みます。実働日の札は 1000px で隠れ（未登録の表示は残す）、「今日」は 380px を切るとアイコンになります。

間隔は詰めぎみです。行の余白は左右 14px・上下 6px（狭い帯では 10px・4px）。時間軸の1時間は週 44px、日 56px で、下限は 26px。

## Elevation & Depth

平らです。区画は面の濃淡と 1px の罫線で分けます。

影を持つのは、画面の上に浮き出るもの（メニュー、ドロップダウン、吹き出し）だけです。

### Shadow Vocabulary
- **popup**（ぼかし 16、真下へ 2、黒 30%）：浮き出る部品。文字を載せる枠には直接掛けず、影だけの枠を後ろに置く（文字がにじむため）。

## Shapes

角は小さく丸めます。予定の帯とラベルは 3px、ボタンと入力欄は 5px、浮き出る部品は 8px。チェックボックスは 3.5px、今日の日付と同期の印は円です。

アイコンは `Themes/Icons.xaml` の線画で、線幅は 1.3〜1.7、端は丸めます。

## Components

### Buttons
高さ 28px、角 5px、文字 13px で、控えめです。
- **主ボタン**：藍の面に on-ai の文字。ホバーは濃さ 0.88、押下は 0.8。無効はくぼみの面と ink-3。
- **控えめのボタン**：面なし。ホバーで淡い藍の面と藍の枠・文字。
- **削除のボタン**：sunday の文字。ホバーで赤みの面。
- **アイコンのボタン**：28px 角。ホバーでくぼみの面。吹き出しの文が読み上げ名になる。
- **無効**：濃さ 0.7。

### 表示の切り替え
横に並ぶ区切りつきの帯です。選んでいるものは藍の面で塗ります。

### 入力欄
高さ 28px、角 5px、枠 1px。焦点で枠が藍になります。

### 予定とタスクの行
左に時刻またはチェック、色の縦線、題名（13px SemiBold、折り返し）、下に添え書き。地球儀とクリップの印は右端に固定します。削除のボタンはホバーかキーボードの焦点で現れます。行は Tab で選べます。

### 予定の帯
時間軸と終日欄の予定は、角 3px の帯です。時間軸では左に 3px のカレンダー色を付け、重なる予定は横に並べます。

### 焦点の輪
藍の 2px、角 6px、部品の 2px 外側。

## Do's and Don'ts

### Do:
- **Do** 色は `DynamicResource` のブラシで指定し、3つの配色すべてに同じ名前で定義する。
- **Do** 日付・時刻・日数に等幅数字を使う。
- **Do** 幅が足りないときは部品を順に畳み、日付・予定・「今日」への道は残す。
- **Do** 期限と残りは実働日で表す。
- **Do** 絵だけのボタンには吹き出しを付ける。

### Don't:
- **Don't** 絵文字や飾りの絵を使う。
- **Don't** 余白の大きいカードを並べて、一度に見える情報量を減らす。
- **Don't** 文字を Opacity で薄くして、読みやすさの基準を割る。
- **Don't** 11px より小さい文字を使う。
