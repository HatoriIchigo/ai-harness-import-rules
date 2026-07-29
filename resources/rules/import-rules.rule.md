---
paths:
  - .claude/harness/config/ai-harness-import-rules.yml
---

## 概要

ai-harness-import-rules は書き込み系ツール（Write / Edit / MultiEdit）の `PostToolUse` で発火し、
書き込んだソースの直接 import を tree-sitter で AST 解析して実ファイルパスへ解決し、
依存規約（`deny`＝禁止／`force`＝回数つき強制）に反したら deny（exit 2）する。
対応言語は C/C++・Python・Java・TypeScript。それ以外の拡張子は対象外＝許可。

- `source_roots` … モジュール表記（Python の `a.b.c`、Java の `com.foo.Bar` 等）を解決する起点（リポジトリルート相対）
- `aliases` … TypeScript の path alias（プレフィックス → 置換）
- `rules[].pattern` … 書き込む側のファイル glob（先頭優先で 1 エントリ適用）
- `rules[].deny` … 解決先がこれらにマッチする import を禁止
- `rules[].force` … 解決先ファイル数（distinct）を回数条件（`:N` / `:N-` / `:N-M`）で強制。修飾子なしは 1 以上

回数修飾子は `force` のみ（`deny` に付けると設定エラー）。実ファイルへ解決できない import（外部・標準ライブラリ）は
数えない。設定不正／有効エントリ無しは対応言語のソース書き込みを全 deny（フェイルクローズ）。

## 設定ファイル

`.claude/harness/config/ai-harness-import-rules.yml`

```yaml
imports:
  # モジュール表記を解決する起点（リポジトリルート相対）
  source_roots:
    - src/main/python
    - src/main/java
  # TypeScript の path alias（プレフィックス → 置換）
  aliases:
    "@/": src/main/ts/
  rules:
    - pattern: "src/main/python/**/layer/*.py"
      deny:                                       # 解決先がこれらにマッチする import を禁止
        - "src/main/python/**/repository/*.py"
        - "src/main/python/**/layer/*.py"
      force:                                      # 解決先ファイル数を回数条件で強制
        - "src/main/python/**/service/*.py"       # 1 ファイル以上
        - "src/main/python/**/util/*.py:1"        # ちょうど 1
        - "src/main/python/**/util/*.py:2-4"      # 2〜4 ファイル
```
