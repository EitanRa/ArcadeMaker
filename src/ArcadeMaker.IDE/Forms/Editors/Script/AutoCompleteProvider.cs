using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using DocumentFormat.OpenXml.EMMA;
using Exp;
using Exp.Spans;

namespace ArcadeMaker.IDE.Forms.Editors.Script;

class AutoCompleteProvider
{
    private readonly SpansTextBox2 _doc;
    private readonly HashSet<string> _usings = [];

    // all engine funcs and properties:
    private static readonly List<AutoCompleteSuggestion> _engineSuggestions =
    [..
        Core.ExpSrc.ExpSrc.AllExternFuncsAndProperties
            .Map(extrn => new AutoCompleteSuggestion(extrn))
    ];

    public AutoCompleteProvider(SpansTextBox2 document)
    {
        _doc = document;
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
            return interpreter.definations
                .Where(d => d.Namespace == nsSpec.text)
                .Select(DefToSug);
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
            IEnumerable<IDefination> clsQuery = interpreter.definations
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

                return cls.Vars
                    .AppendRange<INamedValue>(cls.Funcs.Where(f => f is { Static: true } and not ConstructorDefSpan))
                    .Select(member => member is FuncDefSpan fn ? DefToSug(fn) : new AutoCompleteSuggestion(member.Name, member.Name));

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
            interpreter.AllNamespaces.Select(ns => new AutoCompleteSuggestion("namespace", ns))

            // all definitions
            .AppendRange(interpreter.definations.Select(d => DefToSug(d, d.Namespace is not null && !_usings.Contains(d.Namespace))))

            // all instance members of game objects
            //.AppendRange()

            // all keywords
            .AppendRange(Filter.Keywords.Select(kw => new AutoCompleteSuggestion("keyword", kw)));

        return query;
    }

    private IEnumerable<IDefination> GetUsedDefsByName(string name, Interpreter interpreter) =>
        interpreter.definations.Where(d => d.Name == name && (d.Namespace is null || _usings.Contains(d.Namespace)));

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

    private static AutoCompleteSuggestion DefToSug(IDefination def, bool insertNs)
    {
        Color col = def switch
        {
            FuncDefSpan => AutoCompleteSuggestion.Colors.Func,
            ClassDefSpan => AutoCompleteSuggestion.Colors.Class,
            _ => AutoCompleteSuggestion.Colors.Prop,
        };

        string title = def.Name;
        if (def is FuncDefSpan fn)
        {
            title = fn.Name + fn.GetParamsSignature();
        }

        string? desc = (def as ICanSetAttr)?.GetSummary();

        return new(insertNs ? (def.Namespace ?? "") : "", title, insertNs ? def.GetExpTypeName(false) : def.Name)
        {
            LabelColor = col,
            Description = desc
        };
    }
}