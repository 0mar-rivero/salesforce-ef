using System.Text.RegularExpressions;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce;

/// <summary>The fields a SOSL search (<c>Search</c>) looks in: its <c>IN ... FIELDS</c> clause.</summary>
public enum SalesforceSearchScope
{
    /// <summary>All searchable fields (<c>IN ALL FIELDS</c>).</summary>
    AllFields,

    /// <summary>Name fields (<c>IN NAME FIELDS</c>).</summary>
    NameFields,

    /// <summary>Email fields (<c>IN EMAIL FIELDS</c>).</summary>
    EmailFields,

    /// <summary>Phone fields (<c>IN PHONE FIELDS</c>).</summary>
    PhoneFields,

    /// <summary>The fields Salesforce's global search uses (<c>IN SIDEBAR FIELDS</c>).</summary>
    SidebarFields
}

/// <summary>Helpers for SOSL searches.</summary>
public static class SalesforceSearch
{
    private const string ReservedCharacters = "?&|!{}[]()^~*:\\\"'+-";

    /// <summary>
    /// Escapes SOSL's reserved characters (<c>? &amp; | ! { } [ ] ( ) ^ ~ * : \ " ' + -</c>), so that text, such as
    /// user input, is searched for as written instead of as wildcards and operators.
    /// </summary>
    public static string Escape(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var builder = new System.Text.StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            if (ReservedCharacters.Contains(c))
            {
                builder.Append('\\');
            }

            builder.Append(c);
        }

        return builder.ToString();
    }
}

