using System.Runtime.CompilerServices;
using System.Text;

namespace Sussman.Salesforce;

/// <summary>Reads CSV as Salesforce writes it (RFC 4180: Bulk API 2.0 results, event log files), with LF or CRLF line endings.</summary>
internal static class SalesforceCsv
{
    public static List<List<string>> Parse(string text)
    {
        var parser = new Parser();
        var rows = new List<List<string>>();
        parser.Feed(text, rows);
        if (parser.Finish() is { } last)
        {
            rows.Add(last);
        }

        return rows;
    }

    /// <summary>
    /// The rows of CSV text as it's read: a row is yielded once complete, so a large result never needs to be held
    /// in memory whole. Quoted fields may contain commas, line breaks and doubled quotes (<c>""</c>), split across
    /// reads or not.
    /// </summary>
    public static async IAsyncEnumerable<List<string>> ReadAsync(TextReader reader, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var buffer = new char[16 * 1024];
        var parser = new Parser();
        var completed = new List<List<string>>();
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            parser.Feed(buffer.AsSpan(0, read), completed);
            foreach (var row in completed)
            {
                yield return row;
            }

            completed.Clear();
        }

        if (parser.Finish() is { } last)
        {
            yield return last;
        }
    }

    /// <summary>A CSV parser fed text in pieces of any size.</summary>
    private sealed class Parser
    {
        private List<string> _row = [];
        private readonly StringBuilder _field = new();
        private bool _quoted;
        private bool _quotePending; // inside quotes, a quote that may be the first of a doubled one
        private bool _any;

        /// <summary>Parses <paramref name="text"/>, adding the rows it completes to <paramref name="completed"/>.</summary>
        public void Feed(ReadOnlySpan<char> text, List<List<string>> completed)
        {
            foreach (var c in text)
            {
                if (_quotePending)
                {
                    _quotePending = false;
                    if (c == '"')
                    {
                        _field.Append('"');
                        continue;
                    }

                    // The quotes closed; this character is outside them.
                    _quoted = false;
                }
                else if (_quoted)
                {
                    if (c == '"')
                    {
                        _quotePending = true;
                    }
                    else
                    {
                        _field.Append(c);
                    }

                    continue;
                }

                switch (c)
                {
                    case '"':
                        _quoted = true;
                        _any = true;
                        break;
                    case ',':
                        _row.Add(_field.ToString());
                        _field.Clear();
                        _any = true;
                        break;
                    case '\r':
                        break;
                    case '\n':
                        // An empty line is a row too: one blank value (a one-column result's null).
                        _row.Add(_field.ToString());
                        completed.Add(_row);
                        _row = [];
                        _field.Clear();
                        _any = false;
                        break;
                    default:
                        _field.Append(c);
                        _any = true;
                        break;
                }
            }
        }

        /// <summary>The last row, when the text doesn't end with a line break.</summary>
        public List<string>? Finish()
        {
            if (!_any && _field.Length == 0)
            {
                return null;
            }

            _row.Add(_field.ToString());
            var row = _row;
            _row = [];
            _field.Clear();
            _any = false;
            return row;
        }
    }
}
