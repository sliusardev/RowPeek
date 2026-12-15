namespace RowPeek;

internal sealed record ParsedUrl(Engine Engine, string Host, int Port, string User, string Password, string Database,
    bool Tls, bool VerifyServer, int? ConnectTimeout, IReadOnlyDictionary<string, string> Parameters,
    IReadOnlyList<string> Warnings, bool HasTls, string? TlsCa, string? TlsCert, string? TlsKey);

internal static class ConnectionUrl
{
    private static Engine? Kind(string scheme) => scheme.ToLowerInvariant() switch
    {
        "postgres" or "postgresql" => Engine.PostgreSQL,
        "mysql" or "mysql2" or "mariadb" => Engine.MySQL,
        "sqlite" or "sqlite3" or "file" => Engine.SQLite,
        _ => null
    };

    public static bool LooksLikeUrl(string text) =>
        text.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ||
        text.IndexOf("://", StringComparison.Ordinal) is > 0 and var i && Kind(text[..i]) != null;

    private static FormatException Invalid() => new(Lang.T("Check the connection URL."));

    private static string Decode(string value)
    {
        // UnescapeDataString silently preserves broken escapes, even in credentials.
        for (int i = 0; i < value.Length; i++)
            if (value[i] == '%' && (i + 2 >= value.Length || !Uri.IsHexDigit(value[i + 1]) || !Uri.IsHexDigit(value[i + 2])))
                throw Invalid();
        var decoded = Uri.UnescapeDataString(value);
        if (decoded.Any(char.IsControl)) throw Invalid();
        return decoded;
    }

    public static ParsedUrl Parse(string url)
    {
        url = url.Trim();
        int colon = url.IndexOf(':');
        if (colon <= 0 || url.Contains('#')) throw Invalid();
        string scheme = url[..colon].ToLowerInvariant();
        if (!scheme.All(char.IsAsciiLetterOrDigit)) throw Invalid();
        var engine = Kind(scheme) ?? throw new FormatException(Lang.T("Not a connection URL: unknown scheme „{0}“.", scheme));
        var parts = url[(colon + 1)..].Split('?', 2);
        string address = parts[0];
        if (address.StartsWith("//")) address = address[2..];
        else if (scheme != "file") throw Invalid();

        var warnings = new List<string>();
        string host = "", user = "", password = "", database;
        int port = 0;
        if (engine == Engine.SQLite)
        {
            database = Decode(address);
            if (database.Length > 3 && database[0] == '/' && database[2] == ':') database = database[1..];
            if (string.IsNullOrWhiteSpace(database)) throw Invalid();
        }
        else
        {
            var path = address.Split('/', 2);
            database = path.Length == 2 ? Decode(path[1]) : "";
            string authority = path[0];
            int at = authority.LastIndexOf('@');
            if (at >= 0)
            {
                var login = authority[..at].Split(':', 2);
                user = Decode(login[0]);
                if (login.Length == 2) password = Decode(login[1]);
                if (password.Length > 0 && string.IsNullOrWhiteSpace(user)) throw Invalid();
                authority = authority[(at + 1)..];
            }
            var hosts = authority.Split(',', 2);
            if (hosts.Length > 1) warnings.Add(Lang.T("Only the first host is used."));
            string endpoint = hosts[0];
            int end = endpoint.StartsWith('[') ? endpoint.IndexOf(']') + 1 : endpoint.IndexOf(':');
            if (end < 0) end = endpoint.Length;
            string name = endpoint[..end];
            // A Unix socket: an encoded path as the host (postgres://%2Fvar%2Frun%2Fpostgresql/db), or no host and
            // ?host=/path (PostgreSQL) or ?socket=/path (MySQL) below.
            if (name.StartsWith("%2F", StringComparison.OrdinalIgnoreCase)) host = Decode(name);
            else if (name.Length == 0) host = "";
            else if (Uri.CheckHostName(name) == UriHostNameType.Unknown) throw Invalid();
            else host = name.Trim('[', ']');
            port = engine == Engine.MySQL ? 3306 : 5432;
            if (end < endpoint.Length && (endpoint[end] != ':' || !int.TryParse(endpoint[(end + 1)..], out port) || port is < 1 or > 65535))
                throw new FormatException(Lang.T("The port must be a number from 1 to 65535."));
        }

        string? ca = null, cert = null, keyFile = null;
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ignored = new List<string>();
        bool tls = false, verify = true, hasTls = false;
        int? timeout = null;
        foreach (var pair in (parts.ElementAtOrDefault(1) ?? "").Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var option = pair.Split('=', 2);
            string key = Decode(option[0]).Trim(), value = Decode(option.ElementAtOrDefault(1) ?? "");
            string lower = key.ToLowerInvariant();
            if (engine != Engine.SQLite && (lower == "sslmode" || engine == Engine.MySQL && lower is "ssl" or "ssl-mode"))
            {
                (tls, verify) = value.ToLowerInvariant().Replace('_', '-') switch
                {
                    "disable" or "disabled" or "false" => (false, false),
                    "allow" or "prefer" or "preferred" or "require" or "required" or "true" => (true, false),
                    "verify-ca" or "verify-full" or "verify-identity" => (true, true),
                    _ => throw Invalid()
                };
                hasTls = true;
            }
            else if (engine != Engine.SQLite && lower is "connect_timeout" or "connecttimeout")
            {
                if (!int.TryParse(value, out int seconds) || seconds is < 1 or > 600)
                    throw new FormatException(Lang.T("Check the timeouts: connection 1–600 s, query 0–86400 s."));
                timeout = seconds;
            }
            else if (engine == Engine.PostgreSQL && lower == "host" || engine == Engine.MySQL && lower == "socket")
            {
                if (!value.StartsWith('/')) throw Invalid();
                host = value;
            }
            else if (engine != Engine.SQLite && lower is "sslrootcert" or "ssl-ca") ca = value;
            else if (engine != Engine.SQLite && lower is "sslcert" or "ssl-cert") cert = value;
            else if (engine != Engine.SQLite && lower is "sslkey" or "ssl-key") keyFile = value;
            else if (!Allowed(engine, key, value)) ignored.Add(key);
            else parameters[key] = value;
        }
        if (engine != Engine.SQLite && host.Length == 0) throw Invalid();
        if (ignored.Count > 0) warnings.Add(Lang.T("Ignored: {0}", string.Join(", ", ignored)));
        return new(engine, host, port, user, password, database, tls, verify, timeout, parameters, warnings, hasTls, ca, cert, keyFile);
    }

    private static bool Allowed(Engine engine, string key, string value) =>
        key.Length > 0 && !key.Contains('=') && !key.Contains("password", StringComparison.OrdinalIgnoreCase)
        && DriverParameters.Problem(engine, key, value) == null
        && DriverParameters.Canonical(engine, key)?.Contains("password", StringComparison.OrdinalIgnoreCase) == false;

    public static string Format(Profile profile)
    {
        static string Encode(string s) => Uri.EscapeDataString(s);
        var query = new List<string>();
        string address;
        if (profile.Engine == Engine.SQLite)
        {
            string path = profile.Database.Replace(Path.DirectorySeparatorChar, '/');
            address = "sqlite://" + (path.StartsWith('/') ? "" : "/") +
                string.Join("/", path.Split('/').Select(Encode)).Replace("%3A", ":");
        }
        else
        {
            bool mysql = profile.Engine == Engine.MySQL;
            string host = profile.Host.StartsWith('/') ? Encode(profile.Host)
                : profile.Host.Contains(':') ? $"[{profile.Host.Trim('[', ']')}]" : profile.Host;
            string login = profile.User.Length == 0 ? "" : Encode(profile.User) + "@";
            address = $"{(mysql ? "mysql" : "postgres")}://{login}{host}:{profile.Port}/{Encode(profile.Database)}";
            if (profile.Remote)
                query.Add(mysql ? (profile.VerifyServer ? "ssl-mode=VERIFY_IDENTITY" : "ssl-mode=REQUIRED")
                    : (profile.VerifyServer ? "sslmode=verify-full" : "sslmode=require"));
            if (profile.Remote)
            {
                if (profile.TlsCa != null) query.Add((mysql ? "ssl-ca=" : "sslrootcert=") + Encode(profile.TlsCa));
                if (profile.TlsCert != null) query.Add((mysql ? "ssl-cert=" : "sslcert=") + Encode(profile.TlsCert));
                if (profile.TlsKey != null) query.Add((mysql ? "ssl-key=" : "sslkey=") + Encode(profile.TlsKey));
            }
            if (profile.ConnectTimeout != Profile.DefaultConnectTimeout) query.Add($"connect_timeout={profile.ConnectTimeout}");
        }
        if (profile.DriverParameters != null)
            foreach (var (key, value) in profile.DriverParameters)
                if (Allowed(profile.Engine, key, value)) query.Add($"{Encode(key)}={Encode(value)}");
        return query.Count == 0 ? address : address + "?" + string.Join("&", query);
    }
}
