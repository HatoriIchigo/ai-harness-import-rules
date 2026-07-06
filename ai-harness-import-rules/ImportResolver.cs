namespace ai_harness_import_rules;

/// <summary>解決済み import 1 件（リポジトリ相対パスと、由来する import の行番号）。</summary>
public readonly record struct ResolvedImport(string Path, int Line);

/// <summary>
/// <see cref="RawImport"/>（構文上の import 参照）を、実在するリポジトリ相対ファイルパスへ解決する。
/// モジュール表記は <c>source_roots</c>（リポジトリルート相対）を起点に、相対 import は書き込みファイルの
/// ディレクトリを起点に候補パスを組み立て、<b>ディスク上に実在するもののみ</b>を採用する。
/// 外部ライブラリ・標準ライブラリ等、実ファイルへ解決できない import は結果に含めない。
/// 対応言語は C/C++・Python・Java・TypeScript。
/// </summary>
public static class ImportResolver
{
    /// <summary>
    /// 1 件の import を解決し、実在するファイル（複数になり得る）をリポジトリ相対で返す。
    /// </summary>
    /// <param name="lang">tree-sitter の言語 id。</param>
    /// <param name="imp">解決対象の import 参照。</param>
    /// <param name="writtenFileAbs">書き込んだファイルの絶対パス（相対 import の起点）。</param>
    /// <param name="repoRootAbs">リポジトリルートの絶対パス（source_roots・リポジトリ相対化の基準）。</param>
    /// <param name="sourceRoots">モジュール解決起点（リポジトリルート相対）。空ならルート直下。</param>
    /// <param name="aliases">TypeScript の path alias（プレフィックス → 置換）。</param>
    public static IReadOnlyList<ResolvedImport> Resolve(
        string lang,
        RawImport imp,
        string writtenFileAbs,
        string repoRootAbs,
        IReadOnlyList<string> sourceRoots,
        IReadOnlyDictionary<string, string> aliases)
    {
        var found = new List<ResolvedImport>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fileDir = Path.GetDirectoryName(writtenFileAbs) ?? repoRootAbs;

        void Add(string candidateAbs)
        {
            var full = Path.GetFullPath(candidateAbs);
            if (!File.Exists(full))
            {
                return;
            }
            var rel = ToRepoRelative(full, repoRootAbs);
            if (seen.Add(rel))
            {
                found.Add(new ResolvedImport(rel, imp.Line));
            }
        }

        var roots = Roots(repoRootAbs, sourceRoots);

        switch (lang)
        {
            case "python":
                ResolvePython(imp, fileDir, roots, Add);
                break;
            case "java":
                ResolveJava(imp, roots, repoRootAbs, found, seen);
                break;
            case "typescript":
            case "tsx":
                ResolveTypeScript(imp, fileDir, repoRootAbs, aliases, Add);
                break;
            case "c":
            case "cpp":
                ResolveC(imp, fileDir, roots, Add);
                break;
        }
        return found;
    }

    private static void ResolvePython(RawImport imp, string fileDir, IReadOnlyList<string> roots, Action<string> add)
    {
        if (imp.RelLevel == 0)
        {
            var rel = imp.Spec.Replace('.', '/');
            foreach (var root in roots)
            {
                var baseP = Path.Combine(root, rel);
                AddPythonModule(baseP, imp.Names, add);
            }
        }
        else
        {
            // 相対 import。1 ドット＝現在ファイルのディレクトリ、以降 1 段ずつ上へ。
            var dir = fileDir;
            for (var i = 1; i < imp.RelLevel; i++)
            {
                dir = Path.GetDirectoryName(dir) ?? dir;
            }
            var baseP = string.IsNullOrEmpty(imp.Spec) ? dir : Path.Combine(dir, imp.Spec.Replace('.', '/'));
            AddPythonModule(baseP, imp.Names, add);
        }
    }

    /// <summary>Python: モジュール本体（<c>x.py</c> / <c>x/__init__.py</c>）と、from-import 名のサブモジュールを試す。</summary>
    private static void AddPythonModule(string baseP, IReadOnlyList<string> names, Action<string> add)
    {
        add(baseP + ".py");
        add(Path.Combine(baseP, "__init__.py"));
        foreach (var name in names)
        {
            add(Path.Combine(baseP, name) + ".py");
            add(Path.Combine(baseP, name, "__init__.py"));
        }
    }

    private static void ResolveJava(
        RawImport imp, IReadOnlyList<string> roots, string repoRootAbs,
        List<ResolvedImport> found, HashSet<string> seen)
    {
        var parts = imp.Spec.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (imp.Static && parts.Length > 0)
        {
            parts = parts[..^1]; // static import は末尾のメンバ名を除いてクラス FQN にする。
        }
        if (parts.Length == 0)
        {
            return;
        }

        void Add(string candidateAbs)
        {
            var full = Path.GetFullPath(candidateAbs);
            if (!File.Exists(full))
            {
                return;
            }
            var rel = ToRepoRelative(full, repoRootAbs);
            if (seen.Add(rel))
            {
                found.Add(new ResolvedImport(rel, imp.Line));
            }
        }

        foreach (var root in roots)
        {
            if (imp.Wildcard)
            {
                // import pkg.* — パッケージディレクトリ配下の .java を対象にする。
                var dir = Path.Combine(new[] { root }.Concat(parts).ToArray());
                if (Directory.Exists(dir))
                {
                    foreach (var f in Directory.EnumerateFiles(dir, "*.java"))
                    {
                        Add(f);
                    }
                }
                continue;
            }

            var candidate = Path.Combine(new[] { root }.Concat(parts).ToArray()) + ".java";
            if (File.Exists(candidate))
            {
                Add(candidate);
                continue;
            }
            // ネストクラス／static メンバ参照に備え、末尾 1 段を落として外側クラスのファイルを試す。
            if (parts.Length > 1)
            {
                var outer = parts[..^1];
                Add(Path.Combine(new[] { root }.Concat(outer).ToArray()) + ".java");
            }
        }
    }

    private static void ResolveTypeScript(
        RawImport imp, string fileDir, string repoRootAbs,
        IReadOnlyDictionary<string, string> aliases, Action<string> add)
    {
        string? target = null;
        if (imp.Spec.StartsWith("./") || imp.Spec.StartsWith("../"))
        {
            target = Path.Combine(fileDir, imp.Spec);
        }
        else
        {
            foreach (var kv in aliases)
            {
                if (imp.Spec.StartsWith(kv.Key, StringComparison.Ordinal))
                {
                    target = Path.Combine(repoRootAbs, kv.Value + imp.Spec[kv.Key.Length..]);
                    break;
                }
            }
        }
        if (target is null)
        {
            return; // bare module（node_modules 等）は対象外。
        }

        foreach (var ext in new[] { "", ".ts", ".tsx", ".d.ts", ".mts", ".cts" })
        {
            add(target + ext);
        }
        foreach (var index in new[] { "index.ts", "index.tsx", "index.d.ts" })
        {
            add(Path.Combine(target, index));
        }
    }

    private static void ResolveC(RawImport imp, string fileDir, IReadOnlyList<string> roots, Action<string> add)
    {
        // #include "a/b.h" は拡張子を含む生パス。現在ファイル基準と各 source_root（インクルードルート）で試す。
        add(Path.Combine(fileDir, imp.Spec));
        foreach (var root in roots)
        {
            add(Path.Combine(root, imp.Spec));
        }
    }

    /// <summary>source_roots を絶対パス化する。空なら repoRoot 直下のみ。</summary>
    private static IReadOnlyList<string> Roots(string repoRootAbs, IReadOnlyList<string> sourceRoots)
    {
        if (sourceRoots.Count == 0)
        {
            return new[] { repoRootAbs };
        }
        var list = new List<string>(sourceRoots.Count);
        foreach (var r in sourceRoots)
        {
            list.Add(Path.Combine(repoRootAbs, r));
        }
        return list;
    }

    /// <summary>絶対パスをリポジトリルート相対（<c>/</c> 区切り）へ。ルート外なら絶対パスのまま返す。</summary>
    private static string ToRepoRelative(string abs, string repoRootAbs)
    {
        var rel = Path.GetRelativePath(repoRootAbs, abs);
        if (!rel.StartsWith("..") && !Path.IsPathRooted(rel))
        {
            return rel.Replace('\\', '/');
        }
        return abs.Replace('\\', '/');
    }
}
