using System.Text;

namespace Sussman.EntityFrameworkCore.Salesforce.Design;

/// <summary>Turns Salesforce API names into C# identifiers.</summary>
internal static class CSharpNames
{
    private static readonly HashSet<string> Keywords =
    [
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const", "continue",
        "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern", "false", "finally",
        "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
        "long", "namespace", "new", "null", "object", "operator", "out", "override", "params", "private", "protected",
        "public", "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static", "string",
        "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort",
        "using", "virtual", "void", "volatile", "while"
    ];

    /// <summary>Class names that would clash with common .NET types under implicit usings.</summary>
    private static readonly HashSet<string> ClashingTypeNames = new(StringComparer.Ordinal)
    {
        "Task", "Event", "Action", "Attribute", "Object", "Type", "Exception", "Environment", "File", "Thread", "Timer",
        "Monitor", "Group", "Calendar", "Index", "Range", "Version", "Delegate", "Enum", "String"
    };

    /// <summary>Removes the custom suffix: <c>Invoice__c</c> → <c>Invoice</c>, <c>Parent__r</c> → <c>Parent</c>.</summary>
    public static string StripSuffix(string apiName)
    {
        foreach (var suffix in new[] { "__c", "__r", "__mdt", "__e", "__x", "__b", "__kav" })
        {
            if (apiName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return apiName[..^suffix.Length];
            }
        }

        return apiName;
    }

    /// <summary>A PascalCase identifier: <c>Due_Date__c</c> → <c>DueDate</c>; <c>AnnualRevenue</c> stays.</summary>
    public static string Pascal(string name)
    {
        var builder = new StringBuilder();
        foreach (var word in name.Split(c => !char.IsLetterOrDigit(c)))
        {
            if (word.Length > 0)
            {
                builder.Append(char.ToUpperInvariant(word[0])).Append(word[1..]);
            }
        }

        var identifier = builder.Length == 0 ? "Value" : builder.ToString();
        if (char.IsDigit(identifier[0]))
        {
            identifier = "_" + identifier;
        }

        return Keywords.Contains(identifier) ? "@" + identifier : identifier;
    }

    public static string ClassName(string objectName)
    {
        var name = Pascal(StripSuffix(objectName));
        return ClashingTypeNames.Contains(name) ? "Salesforce" + name : name;
    }

    /// <summary>An API name as a valid identifier, as close to it as possible: <c>Due_Date__c</c> stays.</summary>
    public static string Identifier(string apiName)
    {
        var builder = new StringBuilder(apiName.Length);
        foreach (var c in apiName)
        {
            builder.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
        }

        var identifier = builder.Length == 0 ? "Value" : builder.ToString();
        if (char.IsDigit(identifier[0]))
        {
            identifier = "_" + identifier;
        }

        return Keywords.Contains(identifier) ? "@" + identifier : identifier;
    }

    /// <summary>An object's class name from its API name (<see cref="Identifier"/>), unless it clashes with a <c>System</c> type.</summary>
    public static string ApiClassName(string objectName)
    {
        var name = Identifier(objectName);
        return ClashingTypeNames.Contains(name) ? "Salesforce" + name : name;
    }

    /// <summary>The plural of an API-named class, before its suffix: <c>Invoice__c</c> → <c>Invoices__c</c>.</summary>
    public static string PluralApiName(string name)
    {
        var stripped = StripSuffix(name);
        return stripped.Length == name.Length || stripped.Length == 0 ? Plural(name) : Plural(stripped) + name[stripped.Length..];
    }

    /// <summary>A simple English plural for DbSet names.</summary>
    public static string Plural(string name)
        => name.EndsWith('y') && name.Length > 1 && !"aeiou".Contains(char.ToLowerInvariant(name[^2]))
            ? name[..^1] + "ies"
            : name.EndsWith('s') || name.EndsWith('x') || name.EndsWith("ch") || name.EndsWith("sh")
                ? name + "es"
                : name + "s";

    /// <summary>Returns <paramref name="name"/>, or it with a number appended, so that it isn't in <paramref name="taken"/>.</summary>
    public static string Unique(string name, ISet<string> taken)
    {
        var candidate = name;
        for (var i = 2; !taken.Add(candidate); i++)
        {
            candidate = name + i;
        }

        return candidate;
    }

    public static string StringLiteral(string value)
        => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n") + "\"";

    public static string XmlText(string value)
        => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\r", " ").Replace("\n", " ");

    private static IEnumerable<string> Split(this string value, Func<char, bool> isSeparator)
    {
        var start = 0;
        for (var i = 0; i <= value.Length; i++)
        {
            if (i == value.Length || isSeparator(value[i]))
            {
                yield return value[start..i];
                start = i + 1;
            }
        }
    }
}
