using System.Text.RegularExpressions;
using TreeSitter;

namespace ai_harness_import_rules;

/// <summary>
/// ソース 1 ファイルから取り出した import 参照 1 件（解決前の生情報）。
/// 言語により意味が異なるフィールドは解決器（<see cref="ImportResolver"/>）が言語別に解釈する。
/// </summary>
/// <param name="Line">import 文の開始行（1 始まり）。</param>
/// <param name="Spec">モジュール表記（Python/Java はドット区切り、C/TypeScript は生のパス文字列）。</param>
/// <param name="RelLevel">相対 import の段数（Python の先頭ドット数。C/TS は相対なら 1、絶対 0。Java は 0）。</param>
/// <param name="Names">Python の from-import で列挙された名前（サブモジュール解決に使う）。他言語は空。</param>
/// <param name="Wildcard">Java の <c>import pkg.*;</c>。</param>
/// <param name="Static">Java の <c>import static pkg.Type.member;</c>。</param>
public readonly record struct RawImport(
    int Line,
    string Spec,
    int RelLevel,
    IReadOnlyList<string> Names,
    bool Wildcard,
    bool Static);

/// <summary>
/// tree-sitter（TreeSitter.DotNet）で対象言語のソースを AST 解析し、import 参照を取り出す。
/// 対応言語は C/C++・Python・Java・TypeScript。ノード型は各言語の文法で実測した値を用いる。
/// </summary>
public static class ImportExtractor
{
    private static readonly IReadOnlyList<string> NoNames = Array.Empty<string>();

    private static readonly Regex JavaStatic = new(@"^\s*import\s+static\b", RegexOptions.CultureInvariant);
    private static readonly Regex JavaWildcard = new(@"\.\s*\*\s*;?\s*$", RegexOptions.CultureInvariant);

    /// <summary>ソースを解析し import 参照を列挙する。<paramref name="lang"/> は tree-sitter の言語 id。</summary>
    public static IReadOnlyList<RawImport> Extract(string lang, string source)
    {
        using var language = new Language(lang);
        using var parser = new Parser(language);
        using var tree = parser.Parse(source);
        if (tree is null)
        {
            return Array.Empty<RawImport>();
        }
        var acc = new List<RawImport>();
        Visit(tree.RootNode, lang, acc);
        return acc;
    }

    /// <summary>ノードを再帰的に走査し、import 系ノードを見つけたら抽出する（関数内 import 等も拾うため全走査）。</summary>
    private static void Visit(Node node, string lang, List<RawImport> acc)
    {
        switch (lang)
        {
            case "python":
                PythonNode(node, acc);
                break;
            case "java":
                JavaNode(node, acc);
                break;
            case "typescript":
            case "tsx":
                TypeScriptNode(node, acc);
                break;
            case "c":
            case "cpp":
                CNode(node, acc);
                break;
        }
        foreach (var child in node.NamedChildren)
        {
            Visit(child, lang, acc);
        }
    }

    private static void PythonNode(Node node, List<RawImport> acc)
    {
        switch (node.Type)
        {
            case "import_statement":
                // import a.b.c[, x.y as z] — dotted_name / aliased_import が並ぶ。
                foreach (var c in node.NamedChildren)
                {
                    if (c.Type == "dotted_name")
                    {
                        acc.Add(new RawImport(Line(node), Text(c), 0, NoNames, false, false));
                    }
                    else if (c.Type == "aliased_import")
                    {
                        var dn = FirstOfType(c, "dotted_name");
                        if (dn is not null)
                        {
                            acc.Add(new RawImport(Line(node), Text(dn), 0, NoNames, false, false));
                        }
                    }
                }
                break;

            case "import_from_statement":
                var children = node.NamedChildren.ToList();
                if (children.Count == 0)
                {
                    return;
                }
                var module = children[0];
                var rel = 0;
                var spec = "";
                if (module.Type == "relative_import")
                {
                    foreach (var cc in module.NamedChildren)
                    {
                        if (cc.Type == "import_prefix")
                        {
                            rel = CountDots(Text(cc));
                        }
                        else if (cc.Type == "dotted_name")
                        {
                            spec = Text(cc);
                        }
                    }
                    if (rel == 0)
                    {
                        rel = 1; // relative_import は少なくとも 1 ドット。
                    }
                }
                else if (module.Type == "dotted_name")
                {
                    spec = Text(module);
                }
                else
                {
                    return;
                }

                var names = new List<string>();
                foreach (var c in children.Skip(1))
                {
                    if (c.Type is "dotted_name" or "identifier")
                    {
                        names.Add(LastSegment(Text(c)));
                    }
                    else if (c.Type == "aliased_import")
                    {
                        var dn = FirstOfType(c, "dotted_name") ?? FirstOfType(c, "identifier");
                        if (dn is not null)
                        {
                            names.Add(LastSegment(Text(dn)));
                        }
                    }
                    // wildcard_import（from x import *）は名前を持たない。
                }
                acc.Add(new RawImport(Line(node), spec, rel, names, false, false));
                break;
        }
    }

    private static void JavaNode(Node node, List<RawImport> acc)
    {
        if (node.Type != "import_declaration")
        {
            return;
        }
        var id = FirstOfType(node, "scoped_identifier") ?? FirstOfType(node, "identifier");
        if (id is null)
        {
            return;
        }
        var raw = Text(node);
        var isStatic = JavaStatic.IsMatch(raw);
        var wildcard = JavaWildcard.IsMatch(raw);
        acc.Add(new RawImport(Line(node), Text(id), 0, NoNames, wildcard, isStatic));
    }

    private static void TypeScriptNode(Node node, List<RawImport> acc)
    {
        // import ... from "mod" / export ... from "mod"。source は string ノード。
        if (node.Type is not ("import_statement" or "export_statement"))
        {
            return;
        }
        var s = FirstOfType(node, "string");
        if (s is null)
        {
            return; // export { x } のように from を伴わない場合は string を持たない。
        }
        var spec = StripQuotes(Text(s));
        if (spec.Length > 0)
        {
            var rel = spec.StartsWith("./") || spec.StartsWith("../") ? 1 : 0;
            acc.Add(new RawImport(Line(node), spec, rel, NoNames, false, false));
        }
    }

    private static void CNode(Node node, List<RawImport> acc)
    {
        if (node.Type != "preproc_include")
        {
            return;
        }
        // "..." はローカルインクルード（string_literal）。<...>（system_lib_string）はシステム扱いで対象外。
        var s = FirstOfType(node, "string_literal");
        if (s is null)
        {
            return;
        }
        var spec = StripQuotes(Text(s));
        if (spec.Length > 0)
        {
            acc.Add(new RawImport(Line(node), spec, 1, NoNames, false, false));
        }
    }

    private static Node? FirstOfType(Node node, string type)
    {
        foreach (var child in node.NamedChildren)
        {
            if (child.Type == type)
            {
                return child;
            }
        }
        return null;
    }

    private static int Line(Node node) => node.StartPosition.Row + 1;

    private static string Text(Node node) => node.Text ?? "";

    private static int CountDots(string s)
    {
        var n = 0;
        foreach (var c in s)
        {
            if (c == '.')
            {
                n++;
            }
        }
        return n;
    }

    private static string LastSegment(string dotted)
    {
        var idx = dotted.LastIndexOf('.');
        return idx >= 0 ? dotted[(idx + 1)..] : dotted;
    }

    private static string StripQuotes(string s)
    {
        s = s.Trim();
        if (s.Length >= 2)
        {
            var first = s[0];
            var last = s[^1];
            if ((first == '"' || first == '\'' || first == '`') && first == last)
            {
                return s[1..^1];
            }
        }
        return s;
    }
}
