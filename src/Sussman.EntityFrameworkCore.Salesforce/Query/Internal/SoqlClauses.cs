using System.Text;

namespace Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

/// <summary>
/// The top-level clauses of a hand-written SOQL query (<c>FromSoql</c>), so that LINQ operators can be composed onto it:
/// a filter is combined with its WHERE, an ordering replaces its ORDER BY, and so on. Keywords inside string literals
/// and parentheses (subqueries, function calls) are ignored.
/// </summary>
public sealed record SoqlClauses(
    string Select,
    string From,
    string? Where,
    string? With,
    string? GroupBy,
    string? OrderBy,
    string? Limit,
    string? Offset,
    string? Tail)
{
    private static readonly string[][] Keywords =
    [
        ["SELECT"], ["FROM"], ["WHERE"], ["WITH"], ["GROUP", "BY"], ["ORDER", "BY"], ["LIMIT"], ["OFFSET"],
        // FOR VIEW / FOR REFERENCE / FOR UPDATE, UPDATE TRACKING / UPDATE VIEWSTAT: kept as they are, at the end.
        ["FOR"], ["UPDATE"]
    ];

    /// <summary>Parses the query, or returns <c>null</c> if it doesn't have the shape <c>SELECT ... FROM ...</c>.</summary>
    public static SoqlClauses? Parse(string soql)
    {
        var starts = new List<(string Keyword, int Start, int ContentStart)>();
        var depth = 0;
        var inString = false;

        for (var i = 0; i < soql.Length; i++)
        {
            var c = soql[i];
            if (inString)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == '\'')
                {
                    inString = false;
                }

                continue;
            }

            switch (c)
            {
                case '\'':
                    inString = true;
                    continue;
                case '(':
                    depth++;
                    continue;
                case ')':
                    depth--;
                    continue;
            }

            if (depth != 0 || !char.IsLetter(c) || (i > 0 && IsWordChar(soql[i - 1])))
            {
                continue;
            }

            foreach (var keyword in Keywords)
            {
                if (Match(soql, i, keyword) is { } end)
                {
                    var name = string.Join(" ", keyword);
                    // Once FOR/UPDATE starts the tail, nothing after it is a clause of its own.
                    if (starts.Count > 0 && starts[^1].Keyword is "FOR" or "UPDATE")
                    {
                        break;
                    }

                    starts.Add((name, i, end));
                    i = end - 1;
                    break;
                }
            }
        }

        if (starts is not [("SELECT", var selectStart, _), ("FROM", _, _), ..] || soql[..selectStart].Trim().Length > 0)
        {
            return null;
        }

        string? Clause(string keyword)
        {
            var index = starts.FindIndex(s => s.Keyword == keyword);
            if (index < 0)
            {
                return null;
            }

            var end = index + 1 < starts.Count ? starts[index + 1].Start : soql.Length;
            return soql[starts[index].ContentStart..end].Trim();
        }

        var tailIndex = starts.FindIndex(s => s.Keyword is "FOR" or "UPDATE");
        return new SoqlClauses(
            Clause("SELECT")!,
            Clause("FROM")!,
            Clause("WHERE"),
            Clause("WITH"),
            Clause("GROUP BY"),
            Clause("ORDER BY"),
            Clause("LIMIT"),
            Clause("OFFSET"),
            tailIndex < 0 ? null : soql[starts[tailIndex].Start..].Trim());
    }

    public override string ToString()
    {
        var builder = new StringBuilder("SELECT ").Append(Select).Append(" FROM ").Append(From);
        Append("WHERE", Where);
        Append("WITH", With);
        Append("GROUP BY", GroupBy);
        Append("ORDER BY", OrderBy);
        Append("LIMIT", Limit);
        Append("OFFSET", Offset);
        if (Tail != null)
        {
            builder.Append(' ').Append(Tail);
        }

        return builder.ToString();

        void Append(string keyword, string? content)
        {
            if (content != null)
            {
                builder.Append(' ').Append(keyword).Append(' ').Append(content);
            }
        }
    }

    /// <summary>The index after the keyword's last word if the text at <paramref name="index"/> is that keyword.</summary>
    private static int? Match(string text, int index, string[] words)
    {
        var position = index;
        for (var w = 0; w < words.Length; w++)
        {
            if (w > 0)
            {
                var whitespace = position;
                while (position < text.Length && char.IsWhiteSpace(text[position]))
                {
                    position++;
                }

                if (position == whitespace)
                {
                    return null;
                }
            }

            var word = words[w];
            if (position + word.Length > text.Length
                || string.Compare(text, position, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) != 0
                || (position + word.Length < text.Length && IsWordChar(text[position + word.Length])))
            {
                return null;
            }

            position += word.Length;
        }

        return position;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '.' or ':';
}
