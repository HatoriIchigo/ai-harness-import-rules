# ai-harness-import-rules

> import 依存規約（禁止・回数つき強制）を AST で強制する ai-harness プラグイン。

書き込み系ツール（`Write` / `Edit` / `MultiEdit`）の `PostToolUse` で発火し、書き込んだソースの**直接 import** を **tree-sitter で AST 解析**する。各 import を実ファイルパスへ解決し、設定 `rules` の `deny`（禁止）／`force`（回数つき強制）に反したら **deny（exit 2）** する。レイヤ間の依存規約（例: layer から repository を import 禁止）を強制する。

PostToolUse のため書き込み自体は止められない。deny 時は違反内容を reason で返し、Claude が import を修正して規約に合わせる。

## 対象言語

| 言語 | 拡張子 | import の解決 |
|---|---|---|
| C | `.c` `.h` | `#include "a/b.h"` を書き込みファイル基準と source_roots で解決（`<...>` は対象外） |
| C++ | `.cpp` `.cc` `.cxx` `.hpp` `.hh` `.hxx` | C と同じ |
| Java | `.java` | `import com.foo.Bar;` を `com/foo/Bar.java` へ。`static` は末尾メンバ除去、`.*` はパッケージ dir 内 `.java` 展開 |
| Python | `.py` `.pyi` | `import a.b.c` / `from a.b.c import X` を `a/b/c.py`・`a/b/c/__init__.py` へ。相対 import は現在ファイル基準 |
| TypeScript | `.ts` `.mts` `.cts` `.tsx` | 相対 `./x` を `.ts/.tsx/index.ts` 等へ。alias は `aliases` で解決。bare（node_modules 等）は対象外 |

上記以外の拡張子（`.go` `.rs` `.md` 等）は対象外＝常に許可。外部ライブラリ・標準ライブラリ等、実ファイルへ解決できない import は数えない。

## ルール

| 種別 | 内容 |
|---|---|
| `deny` | いずれかのパターンに解決される import があれば違反（禁止依存） |
| `force` | パターンに解決される distinct ファイル数を回数条件で判定（強制依存） |

- `deny` / `force` のパターンは **import される側（解決先ファイル）** の glob。`pattern` は **書き込む側** の glob。
- 回数修飾子は `force` のみ:

  | 記法 | 意味 |
  |---|---|
  | 修飾子なし | 1 ファイル以上 |
  | `:N` | ちょうど N ファイル |
  | `:N-` | N ファイル以上 |
  | `:N-M` | N〜M ファイル |

  回数はリポジトリ相対 glob に `:` が現れないことを利用し、末尾の `:N` / `:N-` / `:N-M` を切り出して解釈する。`deny` に回数修飾子を付けるのは設定エラー（フェイルクローズ）。
- import が同一ファイルへ複数回解決されても distinct で 1 と数える。自ファイルへの import は数えない。

## 設定（config/ai-harness-import-rules.yml）

```yaml
imports:
  source_roots:                 # モジュール表記の解決起点（リポジトリルート相対）。省略時はルート直下
    - src/main/python
  aliases:                      # TypeScript の path alias（任意）
    "@/": src/main/ts/
  rules:
    - pattern: "src/main/python/**/layer/*.py"   # 対象＝書き込んだファイル側の glob
      deny:  ["src/main/python/**/repository/*.py"]
      force:
        - "src/main/python/**/service/*.py"      # 1 ファイル以上
        - "src/main/python/**/util/*.py:2-4"     # 2〜4 ファイル
```

書き込んだファイルが `pattern` にマッチしたら（複数マッチは先頭優先）そのエントリの規則を適用する。

## 判定フロー

対象言語のソースファイルのみが対象（非ソースは常に許可）。

```
1. 設定が使用不可              → deny（フェイルクローズ。エラー内容を提示）
2. pattern にマッチ（先頭優先）→ import を解決し deny/force を評価：違反あり→deny / なし→許可
3. どの pattern にもマッチせず → 許可（管理対象外）
```

- **解決の基準**: モジュール表記は hook の `cwd`（プロジェクトルート）＋ `source_roots` を起点に、相対 import は書き込みファイルのディレクトリを起点に候補パスを組み立て、ディスク上に実在するもののみ採用する。`cwd` が得られない場合は import を解決できないため検査せず許可する。
- **フェイルクローズ**: `imports` 未設定／`rules` が未設定・空／`deny` に回数修飾子／`force` の回数範囲不正（min > max）／`deny`・`force` いずれも無いエントリ、があると対応言語のソース書き込みを **全て deny**。エラー内容は reason に列挙される。
- テスト等を検査対象外にしたい場合は `pattern` に含めなければよい（3 で許可）。

## 能動スキャン（`ai-harness-main --fire`）

hook は書き込みごとに 1 ファイルを検査する。これに対し `--fire` はプロジェクトの**既存ツリー全体**を一括点検する。`pattern` に合致する全ソースの import を解決し、`deny` / `force` に違反するファイルがあれば **exit 2**（検出）。適用する規則は hook と同じ（複数マッチは先頭優先）。

hook のゲートではないため、exit 2 は書き込みの差し戻しではなく**スキャン結果のレポート**（CI 等で扱えるようコマンドの終了コードへ反映される）。設定が使用不可なら検査対象・規則を決められないため、hook と同じくフェイルクローズで exit 2。

```yaml
fire:
  gitignore: true
  exclude:
    - .git
    - node_modules
```

- `exclude` … 一致するディレクトリを**部分木ごと**枝刈りし、一致するファイルも走査から外す。`pattern` と同じ glob（`**` / `*` / `?`）。フルパスと各 `/` 区切りサフィックスに照合されるため、名前指定（`node_modules`）・パス指定（`.claude/harness`）・glob（`"**/dist"`）のいずれも書ける。
- `gitignore` … `true` で、git が無視する（未追跡かつ ignore の）ファイル／ディレクトリも走査から外す。各階層の `.gitignore`・否定（`!`）・`core.excludesFile`・`.git/info/exclude` を尊重する（git に問い合わせる）。git 未導入・非リポジトリなら警告して無効化し、スキャンは継続。既定は `false`。
- import 解決の基準ルートは、hook の `cwd` に代えて**スキャン対象のプロジェクトルート**（`source_roots` はこれを起点に解く）。`exclude` / `gitignore` で走査から外したファイルも、**import される側**としては解決対象になる（規則の判定は import 元ファイルの単位）。
- 読めない／解析できないファイルは警告ログを出してスキップする（違反として扱わない）。

## エンジン

[TreeSitter.DotNet](https://www.nuget.org/packages/TreeSitter.DotNet)（tree-sitter の .NET バインディング）を使用。ネイティブ grammar（`tree-sitter-*.dll`）は host（ai-harness-main）のリリースに同梱され、host が起動時にフルパスで事前ロードして解決する。ai-harness-constants / ai-harness-file-rules と同じエンジン。

## ビルドと配置

```sh
dotnet build ai-harness-import-rules/ai-harness-import-rules/ai-harness-import-rules.csproj -c Release

# 配布物は lib の管理 DLL のみ: プラグイン DLL・TreeSitter.dll（マネージド）を lib/ へ。
# .deps.json は不要（host の ALC が lib 直下を直接プローブして TreeSitter.dll を解決する）。
BIN=ai-harness-import-rules/ai-harness-import-rules/bin/Release/net10.0
cp "$BIN/ai-harness-import-rules.dll"  <配置先>/lib/
cp "$BIN/TreeSitter.dll"               <配置先>/lib/
# ネイティブ grammar（tree-sitter-*.dll）はプラグイン側では配置しない（host の runtimes/ を共有）。

cp ai-harness-import-rules/config/ai-harness-import-rules.yml  <プロジェクト>/.claude/harness/config/

# common.yml の tools で有効化してから
<配置先>/ai-harness-main --restart
```

`baselib.dll` は host が共有ロードするため `lib/` に置かない。`common.yml` の `tools` に `- ai-harness-import-rules: true` を追加して有効化する。directory-checker / constants / file-rules と同様、有効化時は `ai-harness-import-rules.yml` を必ず同時に置く（設定不備は全 deny）。詳細は `ai-harness-main/docs/plugin-development.md` を参照。

## 構成

```
ai-harness-import-rules/
├── README.md
├── config/
│   └── ai-harness-import-rules.yml   ルール・fire の定義（配置元）
└── ai-harness-import-rules/
    ├── ai-harness-import-rules.csproj
    ├── ImportRulesPlugin.cs          PostToolUse の発火・能動スキャン・判定・reason 生成
    ├── ImportRulesConfig.cs          設定の解釈とバリデーション（回数修飾子の解釈を含む）
    ├── ImportExtractor.cs            tree-sitter で import 参照を抽出
    ├── ImportResolver.cs             import 参照を実ファイルパスへ解決
    ├── FireScanner.cs                能動スキャンの走査（fire.exclude / fire.gitignore）
    └── GlobMatcher.cs                ** 対応の glob 一致（他プラグインと同一）
```
