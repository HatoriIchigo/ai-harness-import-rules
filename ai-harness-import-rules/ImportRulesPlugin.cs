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
///
/// hook とは別に、<c>ai-harness-main --fire</c> の能動スキャン（<see cref="Fire"/>）で既存ツリー全体を
/// 一括点検できる（走査範囲は設定 <c>fire.exclude</c> / <c>fire.gitignore</c> で絞る）。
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

        var logs = new List<LogEntry>();
        var resolved = ResolveImports(filePath, languageId, repoRoot, config, logs);
        foreach (var log in logs)
        {
            yield return log;
        }
        if (resolved is null)
        {
            yield break; // 読み込み・AST 解析に失敗（理由は logs 済み）。検査せず許可。
        }

        var violations = Evaluate(matched, resolved);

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

    /// <summary>
    /// 能動スキャン。<c>ai-harness-main --fire</c> から起動され、<paramref name="projectRoot"/> 配下を走査して、
    /// <c>rules</c> の <c>pattern</c> に合致する全ソースの import を解決し、deny／force に違反するファイルが
    /// あれば exit 2（検出）。走査対象は <c>fire.exclude</c>／<c>fire.gitignore</c> で絞る。
    ///
    /// hook（<see cref="Action"/>）が書き込みごとに 1 ファイルを検査するのに対し、こちらは既存ツリー全体を
    /// 一括点検する。hook のゲートではないため、非 0 は「差し戻し」ではなく検出結果のレポート表示。
    /// import 解決の基準ルートは、<see cref="Action"/> の <c>cwd</c> に代えて <paramref name="projectRoot"/>。
    /// </summary>
    public override IEnumerable<LogEntry> Fire(string projectRoot, PluginResult result)
    {
        var config = ImportRulesConfig.Parse(Config);

        // 設定が使えなければ検査対象・規則を決められない（Action と同じフェイルクローズ）。
        if (!config.IsUsable)
        {
            yield return LogEntry.Warning("設定が使用不可のためスキャンできない（フェイルクローズ）");
            result.ExitCode = 2;
            result.Reason = BuildFireConfigErrorReason(config.Errors);
            yield break;
        }

        var options = FireScanner.ReadOptions(Config);
        yield return LogEntry.Info(
            $"import スキャン開始 root={projectRoot} 除外パターン=[{string.Join(", ", options.Exclude)}] gitignore={options.Gitignore}");

        var scan = FireScanner.Collect(projectRoot, options);
        if (scan.Warning is { } warning)
        {
            yield return LogEntry.Warning(warning);
        }

        var targets = SelectTargets(scan.Files, config);
        yield return LogEntry.Debug($"検査対象ファイル数: {targets.Count}（走査 {scan.Files.Count} 件）");

        var findings = new List<FileFinding>();
        foreach (var target in targets)
        {
            var logs = new List<LogEntry>();
            var resolved = ResolveImports(target.Path, target.LanguageId, projectRoot, config, logs);
            foreach (var log in logs)
            {
                yield return log;
            }
            if (resolved is null)
            {
                continue;
            }

            var violations = Evaluate(target.Rule, resolved);
            if (violations.Count == 0)
            {
                continue;
            }
            yield return LogEntry.Warning($"import 規約違反 {violations.Count} 件: {target.Path}");
            findings.Add(new FileFinding(target.Path, violations));
        }

        if (findings.Count == 0)
        {
            yield return LogEntry.Info("import 規約に違反するファイルは見つからない");
            yield break; // ExitCode 0（問題なし）のまま
        }

        yield return LogEntry.Warning($"import 規約に違反するファイルを {findings.Count} 件検出");
        result.ExitCode = 2;
        result.Reason = BuildFireReason(findings);
    }

    /// <summary>
    /// 走査したファイルから検査対象を選ぶ。<see cref="Action"/> の判定順と同じく、対応言語のソースで、
    /// pattern に合致するもの（複数マッチは先頭優先）だけを、適用する規則とともに残す。
    /// </summary>
    private static List<FireTarget> SelectTargets(IReadOnlyList<string> files, ImportRulesConfig config)
    {
        var targets = new List<FireTarget>();
        foreach (var file in files)
        {
            if (!TryGetLanguageId(file, out var languageId))
            {
                continue; // 対応言語外（.md 等）は対象外
            }
            foreach (var rule in config.Rules)
            {
                if (GlobMatcher.IsMatch(rule.Pattern, file))
                {
                    targets.Add(new FireTarget(file, languageId, rule));
                    break; // 先頭優先
                }
            }
        }
        return targets;
    }

    /// <summary>
    /// 1 ファイルの import を抽出し、実ファイルパスへ解決する（自ファイルへの解決は除く）。
    /// <see cref="Action"/> と <see cref="Fire"/> の共通処理。読み込み・AST 解析に失敗したら null（検査不能）。
    /// ログは <paramref name="logs"/> に積み、呼び出し側が yield する。
    /// </summary>
    /// <param name="filePath">検査するファイル（絶対パス）。</param>
    /// <param name="languageId">tree-sitter の言語 id。</param>
    /// <param name="repoRoot">import 解決の基準ルート（hook は cwd、スキャンは projectRoot）。</param>
    private static List<ResolvedImport>? ResolveImports(
        string filePath, string languageId, string repoRoot, ImportRulesConfig config, List<LogEntry> logs)
    {
        string source;
        try
        {
            source = File.ReadAllText(filePath);
        }
        catch (Exception e)
        {
            logs.Add(LogEntry.Warning($"ファイルを読めないため検査スキップ: {filePath} ({e.GetType().Name})"));
            return null;
        }

        IReadOnlyList<RawImport> imports;
        try
        {
            imports = ImportExtractor.Extract(languageId, source);
        }
        catch (Exception e)
        {
            logs.Add(LogEntry.Error($"AST 解析に失敗（{languageId}）: {filePath} ({e.GetType().Name}: {e.Message})"));
            return null;
        }

        var fileAbs = Path.GetFullPath(filePath);
        var rootAbs = Path.GetFullPath(repoRoot);
        var selfRel = ToRepoRelative(fileAbs, rootAbs);

        var resolved = new List<ResolvedImport>();
        foreach (var imp in imports)
        {
            IReadOnlyList<ResolvedImport> hits;
            try
            {
                hits = ImportResolver.Resolve(
                    languageId, imp, fileAbs, rootAbs, config.SourceRoots, config.Aliases);
            }
            catch (Exception e)
            {
                logs.Add(LogEntry.Warning($"import 解決に失敗（{imp.Spec}）: {e.GetType().Name}"));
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
        return resolved;
    }

    /// <summary>検査対象 1 件（パス・解析に使う言語 ID・適用する規則）。</summary>
    private readonly record struct FireTarget(string Path, string LanguageId, ImportRule Rule);

    /// <summary>スキャンで違反が見つかったファイル 1 件。</summary>
    private readonly record struct FileFinding(string Path, IReadOnlyList<string> Violations);

    /// <summary>reason に列挙する違反ファイルの最大件数と、1 ファイルあたりの違反の最大件数。</summary>
    private const int MaxReportedFiles = 50;
    private const int MaxReportedPerFile = 5;

    private static string BuildFireReason(IReadOnlyList<FileFinding> findings)
    {
        var sb = new StringBuilder();
        sb.Append("import 依存規約に違反しているファイルが ").Append(findings.Count).Append(" 件あります:\n");
        foreach (var finding in findings.Take(MaxReportedFiles))
        {
            sb.Append("- ").Append(finding.Path).Append('\n');
            foreach (var violation in finding.Violations.Take(MaxReportedPerFile))
            {
                sb.Append("    - ").Append(violation).Append('\n');
            }
            if (finding.Violations.Count > MaxReportedPerFile)
            {
                sb.Append("    - …ほか ").Append(finding.Violations.Count - MaxReportedPerFile).Append(" 件\n");
            }
        }
        if (findings.Count > MaxReportedFiles)
        {
            sb.Append("- …ほか ").Append(findings.Count - MaxReportedFiles).Append(" ファイル\n");
        }
        sb.Append("\nルールに沿うよう import を修正してください。");
        return sb.ToString();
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

    /// <summary>hook（<see cref="Action"/>）の設定エラー reason。deny＝書き込みの差し戻し。</summary>
    private static string BuildConfigErrorReason(IReadOnlyList<string> errors) =>
        BuildConfigErrorReason(errors, "ソースファイルの書き込みをブロックしました（フェイルクローズ）");

    /// <summary>能動スキャン（<see cref="Fire"/>）の設定エラー reason。書き込みのゲートではないため文言を分ける。</summary>
    private static string BuildFireConfigErrorReason(IReadOnlyList<string> errors) =>
        BuildConfigErrorReason(errors, "スキャンを実行できません（フェイルクローズ）");

    private static string BuildConfigErrorReason(IReadOnlyList<string> errors, string headline)
    {
        var sb = new StringBuilder();
        sb.Append("ai-harness-import-rules の設定が不正なため、").Append(headline).Append("。\n");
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
