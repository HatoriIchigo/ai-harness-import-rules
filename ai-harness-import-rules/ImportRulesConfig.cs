using System.Collections;
using System.Text.RegularExpressions;

namespace ai_harness_import_rules;

/// <summary>
/// force エントリ 1 件。<see cref="Pattern"/> に解決される import ファイル数（distinct）が
/// <see cref="Min"/>〜<see cref="Max"/>（<see cref="Max"/>=<see cref="int.MaxValue"/> は上限なし）の
/// 範囲内であることを要求する。
/// </summary>
public readonly record struct ForceRule(string Pattern, int Min, int Max);

/// <summary>1 エントリの import ルール。<see cref="Pattern"/> にマッチしたファイルへ deny / force を適用する。</summary>
public sealed class ImportRule
{
    /// <summary>対象＝書き込んだファイル側の glob。</summary>
    public required string Pattern { get; init; }

    /// <summary>import 禁止パターン（解決先がいずれかに一致したら deny）。</summary>
    public IReadOnlyList<string> Deny { get; init; } = Array.Empty<string>();

    /// <summary>import 強制パターン（回数条件つき）。</summary>
    public IReadOnlyList<ForceRule> Force { get; init; } = Array.Empty<ForceRule>();
}

/// <summary>
/// ai-harness-import-rules の設定を解釈・検証した結果。
///
/// スキーマ:
/// <code>
/// imports:
///   source_roots:            # モジュール表記の解決起点（リポジトリルート相対）。省略時は [""]
///     - src/main/python
///   aliases:                 # TypeScript の path alias（任意）。プレフィックス置換
///     "@/": src/main/ts/
///   rules:
///     - pattern: "src/main/python/**/layer/*.py"   # 対象＝書き込んだファイル側の glob
///       deny:  ["src/main/python/**/repository/*.py"]
///       force: ["src/main/python/**/service/*.py",   # 修飾子なし = :1-（1 ファイル以上）
///               "src/main/python/**/util/*.py:2-4"]  # :N / :N- / :N-M
/// </code>
/// 回数修飾子はリポジトリ相対 glob に <c>:</c> が現れないことを利用し、末尾の <c>:N</c> / <c>:N-</c> / <c>:N-M</c> を
/// 切り出して解釈する。<c>deny</c> に回数修飾子を付けるのは設定エラー（フェイルクローズ）。
/// </summary>
public sealed class ImportRulesConfig
{
    /// <summary>モジュール表記の解決起点（リポジトリルート相対）。空なら呼び出し側でルート直下を使う。</summary>
    public IReadOnlyList<string> SourceRoots { get; }

    /// <summary>TypeScript の path alias（プレフィックス → 置換文字列）。</summary>
    public IReadOnlyDictionary<string, string> Aliases { get; }

    public IReadOnlyList<ImportRule> Rules { get; }
    public IReadOnlyList<string> Errors { get; }

    public bool IsUsable => Errors.Count == 0 && Rules.Count > 0;

    private static readonly Regex CountSuffix = new(@"^\d+(-\d*)?$", RegexOptions.CultureInvariant);

    private ImportRulesConfig(
        IReadOnlyList<string> sourceRoots,
        IReadOnlyDictionary<string, string> aliases,
        IReadOnlyList<ImportRule> rules,
        IReadOnlyList<string> errors)
    {
        SourceRoots = sourceRoots;
        Aliases = aliases;
        Rules = rules;
        Errors = errors;
    }

    public static ImportRulesConfig Parse(IReadOnlyDictionary<string, object> config)
    {
        var errors = new List<string>();
        var sourceRoots = new List<string>();
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var rules = new List<ImportRule>();

        var importsRaw = config.TryGetValue("imports", out var im) ? im : null;
        if (importsRaw is not IDictionary imports)
        {
            errors.Add("imports が未設定、またはマップではありません。");
            return new ImportRulesConfig(sourceRoots, aliases, rules, errors);
        }

        ParseSourceRoots(Get(imports, "source_roots"), sourceRoots, errors);
        ParseAliases(Get(imports, "aliases"), aliases, errors);

        var rulesRaw = Get(imports, "rules");
        if (rulesRaw is not IList rulesList || rulesRaw is string)
        {
            errors.Add("imports.rules が未設定、またはリストではありません。");
            return new ImportRulesConfig(sourceRoots, aliases, rules, errors);
        }
        for (var i = 0; i < rulesList.Count; i++)
        {
            ParseRule(rulesList[i], i, rules, errors);
        }
        if (rules.Count == 0 && errors.Count == 0)
        {
            errors.Add("imports.rules に有効なエントリがありません。");
        }
        return new ImportRulesConfig(sourceRoots, aliases, rules, errors);
    }

    private static void ParseSourceRoots(object? raw, List<string> acc, List<string> errors)
    {
        if (raw is null)
        {
            return;
        }
        if (raw is not IList list || raw is string)
        {
            errors.Add("imports.source_roots はリストである必要があります。");
            return;
        }
        foreach (var item in list)
        {
            var s = item?.ToString()?.Trim();
            if (!string.IsNullOrEmpty(s))
            {
                acc.Add(s.Replace('\\', '/'));
            }
        }
    }

    private static void ParseAliases(object? raw, Dictionary<string, string> acc, List<string> errors)
    {
        if (raw is null)
        {
            return;
        }
        if (raw is not IDictionary map)
        {
            errors.Add("imports.aliases はマップである必要があります。");
            return;
        }
        foreach (DictionaryEntry e in map)
        {
            var key = e.Key?.ToString();
            var val = e.Value?.ToString();
            if (!string.IsNullOrEmpty(key) && val is not null)
            {
                acc[key] = val.Replace('\\', '/');
            }
        }
    }

    private static void ParseRule(object? item, int index, List<ImportRule> rules, List<string> errors)
    {
        if (item is not IDictionary map)
        {
            errors.Add($"imports.rules[{index}]: マップである必要があります。");
            return;
        }

        var pattern = Get(map, "pattern")?.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(pattern))
        {
            errors.Add($"imports.rules[{index}]: pattern が未設定です。");
            return;
        }

        var deny = ParseDeny(Get(map, "deny"), index, pattern, errors);
        var force = ParseForce(Get(map, "force"), index, pattern, errors);

        if (deny.Count == 0 && force.Count == 0)
        {
            errors.Add($"imports.rules[{index}] (pattern='{pattern}'): deny・force のいずれも指定されていません。");
            return;
        }

        rules.Add(new ImportRule { Pattern = pattern, Deny = deny, Force = force });
    }

    private static IReadOnlyList<string> ParseDeny(object? raw, int index, string pattern, List<string> errors)
    {
        var result = new List<string>();
        if (raw is null)
        {
            return result;
        }
        if (raw is not IList list || raw is string)
        {
            errors.Add($"imports.rules[{index}] (pattern='{pattern}'): deny はリストである必要があります。");
            return result;
        }
        foreach (var item in list)
        {
            var s = item?.ToString()?.Trim();
            if (string.IsNullOrEmpty(s))
            {
                continue;
            }
            // deny には回数修飾子を付けられない（回数は force のみ）。
            if (HasCountSuffix(s))
            {
                errors.Add($"imports.rules[{index}] (pattern='{pattern}'): deny に回数修飾子は指定できません（値='{s}'）。");
                continue;
            }
            result.Add(s);
        }
        return result;
    }

    private static IReadOnlyList<ForceRule> ParseForce(object? raw, int index, string pattern, List<string> errors)
    {
        var result = new List<ForceRule>();
        if (raw is null)
        {
            return result;
        }
        if (raw is not IList list || raw is string)
        {
            errors.Add($"imports.rules[{index}] (pattern='{pattern}'): force はリストである必要があります。");
            return result;
        }
        foreach (var item in list)
        {
            var s = item?.ToString()?.Trim();
            if (string.IsNullOrEmpty(s))
            {
                continue;
            }
            if (TryParseForce(s, out var fr, out var err))
            {
                result.Add(fr);
            }
            else
            {
                errors.Add($"imports.rules[{index}] (pattern='{pattern}'): {err}");
            }
        }
        return result;
    }

    /// <summary>末尾に回数修飾子（<c>:N</c> / <c>:N-</c> / <c>:N-M</c>）を持つか。</summary>
    private static bool HasCountSuffix(string s)
    {
        var idx = s.LastIndexOf(':');
        return idx >= 0 && CountSuffix.IsMatch(s[(idx + 1)..]);
    }

    /// <summary>
    /// force エントリ文字列を解釈する。末尾の <c>:N</c>（ちょうど N）／<c>:N-</c>（N 以上）／
    /// <c>:N-M</c>（N〜M）を回数条件として切り出す。修飾子なしは <c>:1-</c>（1 以上）。
    /// </summary>
    private static bool TryParseForce(string raw, out ForceRule rule, out string error)
    {
        rule = default;
        error = "";
        var pattern = raw;
        var min = 1;
        var max = int.MaxValue;

        var idx = raw.LastIndexOf(':');
        if (idx >= 0)
        {
            var suffix = raw[(idx + 1)..];
            if (CountSuffix.IsMatch(suffix))
            {
                pattern = raw[..idx].Trim();
                var dash = suffix.IndexOf('-');
                if (dash < 0)
                {
                    min = max = int.Parse(suffix);
                }
                else
                {
                    min = int.Parse(suffix[..dash]);
                    var upper = suffix[(dash + 1)..];
                    max = upper.Length == 0 ? int.MaxValue : int.Parse(upper);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(pattern))
        {
            error = $"force のパターンが空です（値='{raw}'）。";
            return false;
        }
        if (min > max)
        {
            error = $"force の回数範囲が不正です（min > max。値='{raw}'）。";
            return false;
        }
        rule = new ForceRule(pattern, min, max);
        return true;
    }

    private static object? Get(IDictionary map, string key) => map.Contains(key) ? map[key] : null;
}
