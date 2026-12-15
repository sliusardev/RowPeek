using System.Text.RegularExpressions;

namespace RowPeek;

internal sealed record FilterCondition(bool Or, string Column, string Op, string Value, string Second);

internal static partial class FilterBuilder
{
    private static readonly string[] Comparisons = ["=", "≠", "<", "≤", ">", "≥", "IN", "NOT IN", "BETWEEN", "IS NULL", "IS NOT NULL"];
    private static readonly string[] Strings = [.. Comparisons, "contains", "does not contain", "starts with", "ends with", "LIKE", "NOT LIKE", "is empty", "is not empty"];
    private static readonly string[] Booleans = ["=", "≠", "IS NULL", "IS NOT NULL"];
    private static readonly string[] Equalities = ["=", "≠", "IN", "NOT IN", "IS NULL", "IS NOT NULL"];
    private static readonly string[] Nulls = ["IS NULL", "IS NOT NULL"];
    /// PostgreSQL json and xml: no operator compares them with text.
    internal sealed class Opaque;
    /// PostgreSQL jsonb: equality only; LIKE and ordering need a cast the filter grammar does not offer.
    internal sealed class Equatable;
    public static string[] Operators(Type type) => type == typeof(string) ? Strings : type == typeof(bool) ? Booleans
        : type == typeof(Opaque) ? Nulls : type == typeof(Equatable) ? Equalities : Comparisons;

    /// The type the builder offers operators for. PostgreSQL reads json, xml and enums as strings, but text operators fail on them.
    public static Type FilterType(Engine engine, Type type, string sqlType)
    {
        if (engine != Engine.PostgreSQL || type != typeof(string)) return type;
        string t = sqlType.ToLowerInvariant();
        if (t is "json" or "xml") return typeof(Opaque);
        if (t == "jsonb") return typeof(Equatable);
        return t is "text" or "name" or "citext" or "bpchar" or "char" or "\"char\"" or "unknown" || t.StartsWith("character", StringComparison.Ordinal)
            || t.StartsWith("varchar", StringComparison.Ordinal) ? type : typeof(object);
    }
    public static bool NeedsValue(string op) => op is not ("IS NULL" or "IS NOT NULL" or "is empty" or "is not empty");

    [GeneratedRegex(@"\A[+-]?[0-9]+(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?\z")]
    private static partial Regex Numeric();

    public static string Where(IEnumerable<FilterCondition> conditions, Func<string, Type> typeOf)
    {
        var clauses = new List<string>();
        foreach (var c in conditions)
        {
            if (c.Column.Length == 0 || NeedsValue(c.Op) && c.Value.Length == 0 || c.Op == "BETWEEN" && c.Second.Length == 0) continue;
            string name = DataPage.FilterIdentifier(c.Column);
            Type type = typeOf(c.Column);
            if (!Operators(type).Contains(c.Op)) throw new ArgumentOutOfRangeException(nameof(conditions));
            string Literal(string text)
            {
                if (type == typeof(bool))
                    return bool.TryParse(text, out bool value) ? (value ? "TRUE" : "FALSE") : throw new FormatException();
                if (!TableSql.IsNumeric(type)) return "'" + text.Replace("'", "''") + "'";
                string number = text.Trim().Replace(',', '.');
                return Numeric().IsMatch(number) ? number : throw new FormatException(Lang.T("Not a number"));
            }
            string expression;
            switch (c.Op)
            {
                case "IS NULL": case "IS NOT NULL": expression = c.Op; break;
                case "is empty": expression = "= ''"; break;
                case "is not empty": expression = "<> ''"; break;
                case "IN": case "NOT IN":
                    var entries = c.Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    if (entries.Length == 0) continue;
                    expression = $"{c.Op} ({string.Join(", ", entries.Select(Literal))})";
                    break;
                case "BETWEEN": expression = $"BETWEEN {Literal(c.Value)} AND {Literal(c.Second)}"; break;
                case "contains": case "does not contain": case "starts with": case "ends with":
                    // The text is matched as typed: %, _ and the backslash MySQL and PostgreSQL escape with are all literal.
                    string text = c.Value.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_");
                    string pattern = (c.Op == "starts with" ? "" : "%") + text + (c.Op == "ends with" ? "" : "%");
                    expression = (c.Op == "does not contain" ? "NOT LIKE " : "LIKE ") + Literal(pattern) + " ESCAPE '!'";
                    break;
                default:
                    string op = c.Op switch { "≠" => "<>", "≤" => "<=", "≥" => ">=", _ => c.Op };
                    expression = op + " " + Literal(c.Value);
                    break;
            }
            clauses.Add((clauses.Count == 0 ? "" : c.Or ? "OR " : "AND ") + name + " " + expression);
        }
        return string.Join(" ", clauses);
    }
}
