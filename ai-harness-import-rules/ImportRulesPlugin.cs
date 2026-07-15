using System.Text;
using System.Text.Json.Nodes;
using ai_harness_baselib;

namespace ai_harness_import_rules;

/// <summary>
/// import 依存規約を AST で強制するプラグイン。書き込み系ツール（Write / Edit / MultiEdit）の
/// <c>PostToolUse</c> で発火し、書き込んだソースの直接 import を実ファイルパスへ解決して、設定の
/// deny（禁止）／force（回数つき強制）に反したら deny する。
///
/// 判定（対応言語のソースのみ対象。非ソースは常に許可）:
///   1. 設定が使用不可               → deny（フェイルクローズ）
///   2. pattern にマッチ（先頭優先）  → import を解決し deny/force を評価。違反あれば deny
///   3. どの pattern にもマッチせず    → 許可（管理対象外）
///
/// 対応言語は C/C++・Python・Java・TypeScript。それ以外の拡張子は対象外＝許可。
/// </summary>
public sealed class ImportRulesPlugin : PluginBase
{
    public override string PluginName => "ai-harness-import-rules";

    public override string Description =>
        "AST 解析で import を実ファイルへ解決し、依存規約（deny／force）を強制する";

    public override IReadOnlyList<string> Events => new[] { "PostToolUse" };

    public override string ConfigName => "ai-harness-import-rules.yml";

    /// <summary>埋め込み rule（<c>import-rules.rule.md</c>）を各プロジェクトの <c>.claude/rules</c> へ配布する。</summary>
    public override bool ProvidesRule => true;

    private static readonly HashSet<string> TargetTools =
        new(StringComparer.Ordinal) { "Write", "Edit", "MultiEdit" };

    /// <summary>拡張子 → tree-sitter の言語 id。ここに無い拡張子は対象外（許可）。</summary>
    private static readonly Dictionary<string, string> ExtToLang = new(StringComparer.OrdinalIgnoreCase)
    {
        [".c"] = "c", [".h"] = "c",
        [".cpp"] = "cpp", [".cc"] = "cpp", [".cxx"] = "cpp", [".c++"] = "cpp",
        [".hpp"] = "cpp", [".hh"] = "cpp", [".hxx"] = "cpp",
        [".java"] = "java",
        [".py"] = "python", [".pyi"] = "python",
        [".ts"] = "typescript", [".mts"] = "typescript", [".cts"] = "typescript",
        [".tsx"] = "tsx",
    };

    /// <summary>reason に列挙する違反の最大件数。</summary>
    private const int MaxReportedViolations = 20;

    public override IEnumerable<LogEntry> Init()
    {
        yield return LogEntry.Info("初期化");
    }

    public override IEnumerable<LogEntry> Action(HookData data, PluginResult result)
    {
        if (data.Event != HookEvent.PostToolUse)
        {
            yield break;
        }
        var toolName = data.ToolName;
        if (toolName is null || !TargetTools.Contains(toolName))
        {
            yield break;
        }

        var filePath = ExtractFilePath(data);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            yield return LogEntry.Debug($"file_path を取得できないため検査スキップ（tool={toolName}）");
            yield break;
        }

        if (!TryGetLanguageId(filePath, out var languageId))
        {
            yield return LogEntry.Debug($"対応言語外のため対象外: {filePath}");
            yield break;
        }

        var config = ImportRulesConfig.Parse(Config);

        // 1. 設定が使用不可ならフェイルクローズで deny。
        if (!config.IsUsable)
        {
            yield return LogEntry.Warning($"設定が使用不可のため deny（フェイルクローズ）: {filePath}");
            result.ExitCode = 2;
            result.Reason = BuildConfigErrorReason(config.Errors);
            yield break;
        }

        // 2. 先頭でマッチした pattern の規則を適用。
        ImportRule? matched = null;
        foreach (var rule in config.Rules)
        {
            if (GlobMatcher.IsMatch(rule.Pattern, filePath))
            {
                matched = rule;
                break;
            }
        }
        if (matched is null)
        {
            yield return LogEntry.Debug($"どの pattern にもマッチせず対象外: {filePath}");
            yield break;
        }

        // モジュール解決の基準となるリポジトリルート。cwd が無ければ環境要因のため検査せず許可する。
        var repoRoot = data.Cwd;
        if (string.IsNullOrWhiteSpace(repoRoot))
        {
            yield return LogEntry.Warning($"cwd 不明のため import 解決不可・検査スキップ: {filePath}");
            yield break;
        }

        string? source = null;
        string? readError = null;
        try
        {
            source = File.ReadAllText(filePath);
        }
        catch (Exception e)
        {
            readError = $"ファイルを読めないため検査スキップ: {filePath} ({e.GetType().Name})";
        }
        if (readError is not null)
        {
            yield return LogEntry.Warning(readError);
            yield break;
        }

        IReadOnlyList<RawImport> imports;
        string? analyzeError = null;
        try
        {
            imports = ImportExtractor.Extract(languageId, source!);
        }
        catch (Exception e)
        {
            analyzeError = $"AST 解析に失敗（{languageId}）: {filePath} ({e.GetType().Name}: {e.Message})";
            imports = Array.Empty<RawImport>();
        }
        if (analyzeError is not null)
        {
            yield return LogEntry.Error(analyzeError);
            yield break;
        }

        var fileAbs = Path.GetFullPath(filePath);
        var rootAbs = Path.GetFullPath(repoRoot);
        var selfRel = ToRepoRelative(fileAbs, rootAbs);

        var resolved = new List<ResolvedImport>();
        foreach (var imp in imports)
        {
            IReadOnlyList<ResolvedImport> hits;
            string? resolveError = null;
            try
            {
                hits = ImportResolver.Resolve(
                    languageId, imp, fileAbs, rootAbs, config.SourceRoots, config.Aliases);
            }
            catch (Exception e)
            {
                hits = Array.Empty<ResolvedImport>();
                resolveError = $"import 解決に失敗（{imp.Spec}）: {e.GetType().Name}";
            }
            if (resolveError is not null)
            {
                yield return LogEntry.Warning(resolveError);
                continue;
            }
            foreach (var hit in hits)
            {
                if (!string.Equals(hit.Path, selfRel, StringComparison.OrdinalIgnoreCase))
                {
                    resolved.Add(hit);
                }
            }
        }

        var rule2 = matched;
        var violations = Evaluate(rule2, resolved);

        if (violations.Count == 0)
        {
            yield return LogEntry.Debug($"import 規約 OK: {filePath}（解決 {resolved.Count} 件）");
            yield break;
        }

        foreach (var v in violations)
        {
            yield return LogEntry.Warning($"import 規約違反: {filePath}: {v}");
        }
        result.ExitCode = 2;
        result.Reason = BuildViolationReason(filePath, violations);
    }

    /// <summary>deny / force を評価し違反リストを構築する。</summary>
    private static List<string> Evaluate(ImportRule rule, IReadOnlyList<ResolvedImport> resolved)
    {
        var violations = new List<string>();

        // deny: 解決先が禁止パターンに一致したら違反。
        foreach (var hit in resolved)
        {
            foreach (var pattern in rule.Deny)
            {
                if (GlobMatcher.IsMatch(pattern, hit.Path))
                {
                    violations.Add($"禁止された import: '{hit.Path}'（{hit.Line} 行目）は deny '{pattern}' に該当");
                    break; // 同一 import が複数 deny に当たっても 1 件として報告。
                }
            }
        }

        // force: パターンに解決される distinct ファイル数を回数条件で判定。
        var distinct = resolved.Select(r => r.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var force in rule.Force)
        {
            var count = distinct.Count(p => GlobMatcher.IsMatch(force.Pattern, p));
            if (count < force.Min || count > force.Max)
            {
                violations.Add(
                    $"import 強制違反: '{force.Pattern}' に該当する import が {count} ファイル（要: {RangeText(force)}）");
            }
        }

        return violations;
    }

    private static string RangeText(ForceRule force)
    {
        if (force.Min == force.Max)
        {
            return $"ちょうど {force.Min} ファイル";
        }
        if (force.Max == int.MaxValue)
        {
            return $"{force.Min} ファイル以上";
        }
        return $"{force.Min}〜{force.Max} ファイル";
    }

    private static string BuildConfigErrorReason(IReadOnlyList<string> errors)
    {
        var sb = new StringBuilder();
        sb.Append("ai-harness-import-rules の設定が不正なため、ソースファイルの書き込みをブロックしました（フェイルクローズ）。\n");
        sb.Append("ai-harness-import-rules.yml を修正してください:\n- ");
        sb.Append(string.Join("\n- ", errors));
        return sb.ToString();
    }

    private static string BuildViolationReason(string filePath, IReadOnlyList<string> violations)
    {
        var shown = violations.Take(MaxReportedViolations).ToList();
        var sb = new StringBuilder();
        sb.Append("import 依存規約に違反しています: '").Append(filePath).Append("'\n\n");
        sb.Append("違反内容:\n- ");
        sb.Append(string.Join("\n- ", shown));
        if (violations.Count > shown.Count)
        {
            sb.Append($"\n- …ほか {violations.Count - shown.Count} 件");
        }
        sb.Append("\n\nルールに沿うよう import を修正してください。");
        return sb.ToString();
    }

    private static bool TryGetLanguageId(string filePath, out string languageId)
    {
        var ext = Path.GetExtension(filePath);
        return ExtToLang.TryGetValue(ext, out languageId!);
    }

    private static string ToRepoRelative(string abs, string repoRootAbs)
    {
        var rel = Path.GetRelativePath(repoRootAbs, abs);
        if (!rel.StartsWith("..") && !Path.IsPathRooted(rel))
        {
            return rel.Replace('\\', '/');
        }
        return abs.Replace('\\', '/');
    }

    private static string? ExtractFilePath(HookData data) =>
        AsString(GetMember(data.ToolInput, "file_path")) ?? data.FilePath;

    private static JsonNode? GetMember(JsonNode? node, string name) =>
        node is JsonObject obj && obj.TryGetPropertyValue(name, out var v) ? v : null;

    private static string? AsString(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
