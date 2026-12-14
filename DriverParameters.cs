using System.Data.Common;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;

namespace RowPeek;

/// Extra connection-string options typed by the user, one key=value per line, passed to the driver as is.
/// Keys RowPeek sets itself (the host, port, user, password and database, and what its features rely on) are refused,
/// whatever alias they are written with.
internal static class DriverParameters
{
    private static DbConnectionStringBuilder Builder(Engine engine) => engine switch
    {
        Engine.MySQL => new MySqlConnectionStringBuilder(),
        Engine.PostgreSQL => new NpgsqlConnectionStringBuilder(),
        _ => new SqliteConnectionStringBuilder()
    };

    /// Keys with a field of their own in the connection dialog, or that RowPeek relies on.
    private static readonly Dictionary<Engine, string[]> Reserved = new()
    {
        [Engine.MySQL] = ["Server", "Port", "User ID", "Password", "Database", "Connection Timeout", "Default Command Timeout",
            "SslCa", "SslCert", "SslKey", "CertificateFile", "CertificatePassword",
            "SSL Mode", "Pooling", "Use Affected Rows", "Allow User Variables", "Allow Zero DateTime", "Treat Tiny As Boolean", "GUID Format"],
        [Engine.PostgreSQL] = ["Host", "Port", "Username", "Password", "Database", "Timeout", "Command Timeout", "Timezone",
            "Pooling", "Options", "SSL Mode", "Root Certificate", "SSL Certificate", "SSL Key", "SSL Password"],
        [Engine.SQLite] = ["Data Source", "Mode", "Pooling", "Default Timeout"]
    };

    private static readonly Dictionary<Engine, HashSet<string>> reservedKeys = new();

    /// The driver's own spelling of a key ("user" → "User ID"), or null when the driver does not know it.
    internal static string? Canonical(Engine engine, string key)
    {
        var probe = Builder(engine);
        // MySqlConnector throws for an unknown key even when clearing it; the others only know their keys by name.
        try { probe[key] = null; }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException) { return null; }
        if (probe is NpgsqlConnectionStringBuilder or SqliteConnectionStringBuilder && !probe.ContainsKey(key)) return null;
        return CanonicalOf(probe, key);
    }

    private static string CanonicalOf(DbConnectionStringBuilder probe, string key)
    {
        // A value of the right type is needed to see the stored name; a known key accepts its own default.
        foreach (var sample in new object?[] { "1", "true", "x", "ReadOnly", "Disable", "None" })
        {
            try
            {
                probe[key] = sample;
                var stored = new DbConnectionStringBuilder { ConnectionString = probe.ConnectionString };
                foreach (string name in stored.Keys) return name;
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidCastException or OverflowException or KeyNotFoundException) { }
        }
        return key;
    }

    private static HashSet<string> ReservedKeys(Engine engine)
    {
        lock (reservedKeys)
        {
            if (!reservedKeys.TryGetValue(engine, out var set))
                reservedKeys[engine] = set = new(Reserved[engine].Select(k => Canonical(engine, k) ?? k), StringComparer.OrdinalIgnoreCase);
            return set;
        }
    }

    /// Why this key=value cannot be used, or null when the driver takes it.
    internal static string? Problem(Engine engine, string key, string value)
    {
        if (Canonical(engine, key) is not { } canonical) return Lang.T("The driver does not know the key {0}.", key);
        if (ReservedKeys(engine).Contains(canonical)) return Lang.T("{0} is set by RowPeek itself, so it cannot be changed here.", key);
        try { Builder(engine)[key] = value; }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidCastException or OverflowException)
        { return Lang.T("{0} does not accept the value {1}.", key, value); }
        return null;
    }

    /// Reads the text of the dialog field: the parameters it holds and a message for each line that cannot be used.
    internal static (Dictionary<string, string> Values, List<string> Problems) Parse(Engine engine, string? text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        foreach (var raw in (text ?? "").Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) { problems.Add(Lang.T("Write {0} as key=value.", line)); continue; }
            string key = line[..eq].Trim(), value = line[(eq + 1)..].Trim();
            if (Problem(engine, key, value) is { } problem) problems.Add(problem);
            else values[key] = value;
        }
        return (values, problems);
    }

    internal static string Format(IReadOnlyDictionary<string, string>? values) =>
        values == null ? "" : string.Join("\n", values.Select(p => $"{p.Key}={p.Value}"));

    /// Adds the parameters a driver takes to its connection string; anything else (reserved, unknown) is left out.
    internal static void Apply(DbConnectionStringBuilder builder, Engine engine, IReadOnlyDictionary<string, string>? values)
    {
        foreach (var (key, value) in values ?? new Dictionary<string, string>())
            if (Problem(engine, key, value) == null) builder[key] = value;
    }
}
