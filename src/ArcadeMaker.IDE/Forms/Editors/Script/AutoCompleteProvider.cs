using System;
using System.Collections.Generic;
using System.Text;
using ArcadeMaker.Core.ExpSrc;
using ArcadeMaker.IDE.Items;
using Exp;
using Exp.Spans;

namespace ArcadeMaker.IDE.Forms.Editors.Script;

class AutoCompleteProvider
{
    private readonly SpansTextBox2 _doc;
    private readonly GameObject? _gameObject;
    private readonly HashSet<string> _usings = [];

    // all engine funcs and properties:
    private static readonly List<AutoCompleteSuggestion> _engineStaticFuncsSuggestions =
    [..
        Core.ExpSrc.ExpSrc.AllExternFuncsAndProperties
            .Where(extrn => extrn is ExternEngineFunc { Static: true })
            .Select(extrn => new AutoCompleteSuggestion(extrn)).ToArray()
    ];
    private static readonly List<AutoCompleteSuggestion> _engineInstMembersSuggestions =
    [..
        Core.ExpSrc.ExpSrc.AllExternFuncsAndProperties
            .Where(extrn => extrn is ExternEngineProperty or ExternEngineFunc { Static: false })
            .Select(extrn => new AutoCompleteSuggestion(extrn)).ToArray()
    ];

    public AutoCompleteProvider(SpansTextBox2 document, GameObject? gameObject)
    {
        _doc = document;
        _gameObject = gameObject;
    }

    private void UpdateUsings()
    {
        _usings.Clear();
        _usings.AddRange(ArcadeMaker.Core.ExpSrc.ExpSrc.GlobalUsings);
        _usings.AddRange(ScriptDocument.FromCode(_doc.Spans.ToArray(), "futile").Usings);
    }

    public IEnumerable<AutoCompleteSuggestion> GetSuggestions(int cursor, Interpreter interpreter)
    {
        TextSpan[] spans = _doc.Spans.ToArray();
        IEnumerable<AutoCompleteSuggestion> suggestions = [];

        List<TextSpan> expr = ReadExprBeforeCaret(spans, cursor);

        UpdateUsings();
        suggestions = FindAllPossibilities(expr, interpreter);

        return suggestions.OrderBy(s => s.DisplayText);
    }

    private List<TextSpan> ReadExprBeforeCaret(TextSpan[] spans, int cursor)
    {
        List<TextSpan> exprSpans = [];

        int spanIndex = GetSpanIndex(spans, cursor);
        bool startsOnDot = spans.ElementAtOrDefault(spanIndex) is { type: SpanType.DotCom, text: "." };
        if (!startsOnDot)
            spanIndex--;
        bool end = false, prevWasWord = true;
        for (; !end && spanIndex >= 0; spanIndex--)
        {
            TextSpan span = spans[spanIndex];

            // skip non-code spans (spaces and comments)
            if (span.type is SpanType.Comment or SpanType.MultiLineComment or SpanType.Space)
                continue;

            // "new" keyword -> read & break
            if (span.type == SpanType.Normal && span.text == InstInitSpan.Keyword)
                end = true;

            // dot -> read
            else if (span is { type: SpanType.DotCom, text: "." })
            {
                if (prevWasWord)
                    prevWasWord = false;
                else
                    break;
            }

            // :: -> read
            else if (span is { type: SpanType.DotCom, text: NamespaceSpecificationSpan.Symbol_Const })
            {
                if (!prevWasWord)
                    break;
                prevWasWord = false;
            }

            // non-keyword word -> read
            else if (span.type is SpanType.Normal)
            {
                if (prevWasWord || Filter.Keywords.Contains(span.text))
                    break;
                prevWasWord = true;
            }

            else break;

            exprSpans.Insert(0, span);
        }

        return exprSpans;
    }

    private IEnumerable<AutoCompleteSuggestion> FindAllPossibilities(List<TextSpan> expr, Interpreter interpreter)
    {
        if (expr.Count == 0)
            return GetSuggestionsForEmptyExpr(interpreter);

        string? nsFilter = null;

        // ns:: ...
        if (expr.Count == 2 && expr[0] is { type: SpanType.Normal } nsSpec && expr[1] is { type: SpanType.DotCom, text: NamespaceSpecificationSpan.Symbol_Const })
        {
            var q = DiscludeFuncOverloads(interpreter.definations.RemoveInternals().Where(d => d.Namespace == nsSpec.text), d => false, out var funcs, true)
                .Select(DefToSug);
            if (nsSpec.text == ExpSrc.EngineNamespace)
                q = q.AppendRange(funcs);
            return q;
        }

        // new...
        else if (expr[0] is { type: SpanType.Normal } word && word.text == InstInitSpan.Keyword)
        {
            // check for ns filter
            if (expr.Count == 3 && expr[1].type is SpanType.Normal && expr[2] is { type: SpanType.DotCom, text: NamespaceSpecificationSpan.Symbol_Const }) // new ns ::
            {
                nsFilter = expr[1].text;
            }

            // skip invalid "new" expressions
            else if (expr.Count >= 2)
            {
                return [];
            }
            
            // prepare the query
            IEnumerable<IDefination> clsQuery = interpreter.definations.RemoveInternals()
                .Where(d => d is ClassDefSpan or ExternClassDefSpan { IsEnum: false, IsInterface: false });

            // respect ns filter
            if (nsFilter is not null)
                clsQuery = clsQuery.Where(d => d.Namespace == nsFilter);

            return clsQuery.Select(d =>
            {
                bool fromUnusedNs = nsFilter is null && !_usings.Contains(d.Namespace!);
                return DefToSug(d, fromUnusedNs);
            });
        }
        else
        {
            // ClassName.x ...
            if (expr[0] is { type: SpanType.Normal } i0span && expr.Last() is { type: SpanType.DotCom, text: "." })
            {
                // parse full class name
                string clsName;
                if (expr.Count == 2)
                    clsName = i0span.text;
                else if (expr.Count == 4 && expr[1] is { type: SpanType.DotCom, text: NamespaceSpecificationSpan.Symbol_Const } && expr[2] is { type: SpanType.Normal } clsNameSpan)
                {
                    nsFilter = i0span.text;
                    clsName = clsNameSpan.text;
                }
                else goto EndIf;

                // check if it's a known class name
                IDefination? clsdef = null;
                if (nsFilter is not null)
                {
                    clsdef = interpreter.GetDef(nsFilter, clsName);
                }
                else
                {
                    IEnumerable<IDefination> matchingDefs = GetUsedDefsByName(clsName, interpreter);
                    int count = matchingDefs.Count();

                    if (count != 1)
                    {
                        // it is an unknown def / ambigous error, do not suggest anything
                        return [];
                    }

                    clsdef = matchingDefs.First();
                }

                if (clsdef is not ClassDefSpan cls)
                    return [];

                return cls.Vars.RemoveInternals()
                    .Select(prop => new AutoCompleteSuggestion("", prop.Name)
                    {
                        DisplayTextColor = AutoCompleteSuggestion.Colors.Prop,
                        Description = $"{(prop.Const ? ConstWordSpan.Keyword : SetWordSpan.Keyword)} {cls.GetExpTypeName(false)}.{prop.Name}" + // example: var std::Bar.foo
                                      (((ICanSetAttr)prop).GetSummary() is { } sum && !string.IsNullOrWhiteSpace(sum) ? $"\n\n{sum}" : "")      //          Controls something terrible.
                    })
                    .PrependRange(GetOverloadsWithFewestParams(cls.Funcs.RemoveInternals().Where(f => f is { Static: true } and not ConstructorDefSpan), insertNs => false));
                    
            EndIf:;
            }
        }

        return [];
    }

    private IEnumerable<AutoCompleteSuggestion> GetSuggestionsForEmptyExpr(Interpreter interpreter)
    {
        IEnumerable<AutoCompleteSuggestion> query;

        query =
            // all namespaces
            interpreter.AllNamespaces
            .Select(ns => new AutoCompleteSuggestion("", ns) { Description = NamespaceWordSpan.Keyword + ' ' + ns })

            // all definitions
            .AppendRange(DiscludeFuncOverloads(interpreter.definations.RemoveInternals(), InsertNs, out var funcs, engineStaticsOnly: _gameObject is null)
            .Select(d => DefToSug(d, InsertNs(d))))
            .AppendRange(funcs)

            // all instance members of game objects
            //.AppendRange()

            // all keywords
            .AppendRange(Filter.Keywords.Select(kw => new AutoCompleteSuggestion("keyword", kw)));

        return query;

        bool InsertNs(IDefination d) => d.Namespace is not null && !_usings.Contains(d.Namespace);
    }

    private IEnumerable<IDefination> GetUsedDefsByName(string name, Interpreter interpreter) =>
        interpreter.definations.RemoveInternals().Where(d => d.Name == name && (d.Namespace is null || _usings.Contains(d.Namespace)));
        
    private static int GetSpanIndex(TextSpan[] spans, int cursor)
    {
        int i = 0, spanIndex = 0;
        foreach (TextSpan span in spans)
        {
            i += span.text.Length;
            if (i > cursor)
                break;
            spanIndex++;
        }
        return spanIndex;
    }

    private static AutoCompleteSuggestion DefToSug(IDefination def) => DefToSug(def, false);

    private static AutoCompleteSuggestion DefToSug(IDefination def, bool insertNs, string?[]? overloadsDescriptions = null)
    {
        Color col = def switch
        {
            FuncDefSpan => AutoCompleteSuggestion.Colors.Func,
            ClassDefSpan or ExternClassDefSpan => AutoCompleteSuggestion.Colors.Class,
            _ => AutoCompleteSuggestion.Colors.Prop,
        };

        string title = def.Name;
        if (def is FuncDefSpan fn)
            title = fn.Name + fn.GetParamsSignature();

        string? desc = def switch
        {
            FuncDefSpan func => GetDesc(func),

            AttributeDefSpan attr => GetDesc(attr),

            ClassDefSpan cls => GetDesc(cls),

            ExternClassDefSpan cls => GetDesc(cls),

            _ => def.GetExpTypeName(true)
        };

        return new(insertNs ? (def.Namespace ?? "") : "", title, insertNs ? def.GetExpTypeName(false) : def.Name)
        {
            DisplayTextColor = col,
            Description = desc,
            OverloadsDescriptions = overloadsDescriptions
        };
    }

    /// <summary>Adds engine funcs (and props if !<paramref name="engineStaticsOnly"/>) to <paramref name="funcs"/>!</summary>
    private static IEnumerable<T> DiscludeFuncOverloads<T>(IEnumerable<T> src, Func<FuncDefSpan, bool> insertNs, out IEnumerable<AutoCompleteSuggestion> funcs, bool engineStaticsOnly)
    {
        funcs =
            GetOverloadsWithFewestParams(src.OfType<FuncDefSpan>().Where(f => f.Namespace != ExpSrc.EngineNamespace), insertNs)
            .AppendRange(_engineStaticFuncsSuggestions);
        if (!engineStaticsOnly)
            funcs = funcs.AppendRange(_engineInstMembersSuggestions);

        return src.Where(item => item is not FuncDefSpan);
    }

    /// <summary>
    /// Returns the overload with the fewest parameters count from each group of overloads.
    /// </summary>
    private static IEnumerable<AutoCompleteSuggestion> GetOverloadsWithFewestParams(IEnumerable<FuncDefSpan> src, Func<FuncDefSpan, bool> insertNs)
    {
        foreach (var nsGroup in src.RemoveInternals().OrderBy(f => f.Args.Length).GroupBy(f => f.Namespace))
        {
            foreach (var _overloads in nsGroup.GroupBy(f => f.Name))
            {
                var overloads = _overloads.ToArray();
                FuncDefSpan first = overloads[0];
                yield return DefToSug(first, insertNs(first), overloads.Length == 1 ? null : overloads.TakeLast(overloads.Length - 1).Select(GetDesc).ToArray());
            }
        }
    }

    private static string GetDesc(FuncDefSpan func)
    {
        StringBuilder sb = new(FuncDefSpan.Keyword_Const + ' ' + func.GetSignature(true));

        //if (func.Def?.Name is { } defname)
        //    sb.AppendJoin(null, defname, ".");
        //sb.AppendJoin(null, func.Name, func.GetParamsSignature());
        if (func.GetSummary() is { } sum && !string.IsNullOrWhiteSpace(sum))
            sb.AppendJoin(null, "\n\n", sum);
        if (func.Args.Length >= 1)
        {
            sb.Append("\n\nParameters:");
            foreach (var p in func.Args)
            {
                sb.AppendJoin(null, "\n   ", p.Name, p.NotNull ? "" : "?", ": ", p.GetSummary());
            }
        }

        return sb.ToString();
    }

    private static string GetDesc(AttributeDefSpan attr)
    {
        StringBuilder sb = GetDesc(attr, AttributeDefSpan.Keyword);

        sb.Append("\n\n");
        if (attr.Params.Length == 0)
        {
            sb.Append("This attribute is parameterless.");
        }
        else
        {
            sb.Append("Parameters:");
            foreach (var p in attr.Params)
                sb.Append("\n   ").Append(p.Name).Append(": ").Append(p.GetPrintableTypeName());
        }

        return sb.ToString();
    }

    private static string GetDesc(ClassDefSpan cls)
    {
        StringBuilder sb = GetDesc(cls, ClassDefSpan.Keyword);
        return sb.ToString();
    }

    private static string GetDesc(ExternClassDefSpan cls)
    {
        StringBuilder sb = GetDesc(cls, $"{ExternClassDefSpan.Keyword_Const} {ClassDefSpan.Const_Keyword}");
        return sb.ToString();
    }

    private static StringBuilder GetDesc(IDefination def, string prefix)
    {
        StringBuilder sb = new(prefix);

        sb.Append(' ').Append(def.GetExpTypeName(false));
        if ((def as ICanSetAttr)?.GetSummary() is { } sum && !string.IsNullOrWhiteSpace(sum))
            sb.Append("\n\n").Append(sum);

        return sb;
    }
}