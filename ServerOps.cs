using System.Data.Common;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace RowPeek;

internal record ServerSession(long Id, string User, string Client, string Database, string Activity,
    string State, string Wait, double Seconds, string Query, bool Self, bool Idle, bool Mine)
{
    public string Label => Self ? User + " " + Lang.T("(this connection)") : User;
}

internal record Account(string Name, string Host, string Details = "")
{
    /// A MariaDB role: named without a host, has no password.
    public bool Role { get; init; }
    public string Label => Role ? $"{Name} ({Lang.T("role")})" : Host == "" ? Name : $"{Name}@{Host}";
    public override string ToString() => Label;
}

internal record GrantTarget(string Kind, string Schema = "", string Table = "")
{
    public override string ToString() => $"{Kind}  {Schema}{(Table == "" ? "" : "." + Table)}";
}

internal record Permission(string Object, string Rights, GrantTarget? Target, string Raw = "");
internal record AdminSql(string Sql, string Display)
{
    public AdminSql(string sql) : this(sql, sql) { }
    public override string ToString() => Display;
}

internal sealed class ServerOps(Profile p)
{
    public bool My => p.Engine == Engine.MySQL;
    public bool Locked => p.ReadOnly;
    public bool LockedTarget(GrantTarget target) => target.Kind == "SERVER"
        ? Locked || p.ReadOnlySchemas is { Count: > 0 } : p.IsReadOnly(target.Schema);

    static async Task<List<T>> Read<T>(DbConnection db, string sql, Func<DbDataReader,T> map,
        CancellationToken token, params object[] args)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var arg in args) TableSql.Parameter(cmd, arg);
        using var reader = await cmd.ExecuteReaderAsync(token);
        var rows = new List<T>();
        while (await reader.ReadAsync(token)) rows.Add(map(reader));
        return rows;
    }

    public Task<List<ServerSession>> Sessions(DbConnection db, CancellationToken token) =>
        Read(db, My ? """
            SELECT ID, USER, HOST, DB, COMMAND, STATE, '', TIME, INFO, ID=CONNECTION_ID(),
                   COMMAND='Sleep', USER=SUBSTRING_INDEX(USER(),'@',1) FROM information_schema.PROCESSLIST
            """ : """
            SELECT pid, usename, concat(client_addr, ':', client_port), datname, application_name,
                   state, concat_ws('/', wait_event_type, wait_event),
                   extract(epoch from clock_timestamp()-query_start)::float8, query,
                   pid=pg_backend_pid(), state='idle', usename=current_user
            FROM pg_stat_activity WHERE backend_type='client backend'
            """, r => new ServerSession(Convert.ToInt64(r[0]), S(r,1), S(r,2), S(r,3), S(r,4), S(r,5),
                S(r,6), r.IsDBNull(7) ? 0 : Math.Round(Convert.ToDouble(r[7]),1), S(r,8),
                Convert.ToBoolean(r[9]), !r.IsDBNull(10) && Convert.ToBoolean(r[10]),
                !r.IsDBNull(11) && Convert.ToBoolean(r[11])), token);

    static string S(DbDataReader r, int i) => r[i].ToString() ?? "";

    /// <paramref name="protectedId"/>: the session's own connection when <paramref name="db"/> is a side connection.
    public async Task Stop(DbConnection db, long id, bool kill, CancellationToken token, long? protectedId = null)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = My ? "SELECT CONNECTION_ID()" : "SELECT pg_backend_pid()";
        if (id <= 0 || id == protectedId || id == Convert.ToInt64(await cmd.ExecuteScalarAsync(token)))
            throw new InvalidOperationException(Lang.T("Cannot stop this connection."));
        if (My)
        {
            cmd.CommandText = kill ? $"KILL {id}" : $"KILL QUERY {id}";
            await cmd.ExecuteNonQueryAsync(token);
        }
        else
        {
            TableSql.Parameter(cmd, checked((int)id));
            cmd.CommandText = kill ? "SELECT pg_terminate_backend(@v0)" : "SELECT pg_cancel_backend(@v0)";
            if (await cmd.ExecuteScalarAsync(token) is not true)
                throw new InvalidOperationException(Lang.T("The session was not found or you lack the rights."));
        }
    }

    public async Task<List<Account>> Users(DbConnection db, CancellationToken token)
    {
        if (!My) return await Read(db, """
            SELECT rolname, concat('LOGIN=',rolcanlogin,'  SUPERUSER=',rolsuper,'  CREATEDB=',rolcreatedb,
                '  CREATEROLE=',rolcreaterole,'  REPLICATION=',rolreplication,'  VALID UNTIL ',coalesce(rolvaliduntil::text,'∞'),
                '  IN ROLE ',(SELECT string_agg(pg_get_userbyid(roleid), ', ') FROM pg_auth_members WHERE member=r.oid))
            FROM pg_roles r ORDER BY rolname
            """, r => new Account(S(r,0), "", S(r,1)), token);
        try
        {
            var fields = await Read(db, "SHOW COLUMNS FROM mysql.user", r => S(r,0), token);
            var cols = new[] { "plugin", "account_locked", "password_expired", "password_lifetime", "password_last_changed" }
                .Where(x => fields.Contains(x, StringComparer.OrdinalIgnoreCase)).ToArray();
            string role = fields.Contains("is_role", StringComparer.OrdinalIgnoreCase) ? "is_role" : "'N'";
            return await Read(db, $"SELECT User,Host,{role}" + string.Concat(cols.Select(x => "," + p.Quote(x))) +
                " FROM mysql.user ORDER BY User,Host", r => S(r,2) == "Y"
                    ? new Account(S(r,0), "", "") { Role = true }
                    : new Account(S(r,0), S(r,1), string.Join("  ", cols.Select((x,i) => x + "=" + S(r,i+3)))), token);
        }
        catch (MySqlConnector.MySqlException ex) when (ex.Number is 1044 or 1142 or 1143)
        {
            throw new InvalidOperationException(Lang.T("Reading users needs SELECT on mysql.user."));
        }
    }

    public Task<List<GrantTarget>> Targets(DbConnection db, CancellationToken token) =>
        Read(db, My ? """
            SELECT 'SERVER','','' UNION ALL SELECT 'DATABASE',schema_name,'' FROM information_schema.schemata
            UNION ALL SELECT 'TABLE',table_schema,table_name FROM information_schema.tables
            """ : """
            SELECT 'DATABASE',datname,'' FROM pg_database WHERE NOT datistemplate
            UNION ALL SELECT 'SCHEMA',schema_name,'' FROM information_schema.schemata
            UNION ALL SELECT 'ALL TABLES',schema_name,'' FROM information_schema.schemata
            UNION ALL SELECT 'TABLE',table_schema,table_name FROM information_schema.tables
            """, r => new GrantTarget(S(r,0), S(r,1), S(r,2)), token);

    public async Task<List<Permission>> Privileges(DbConnection db, Account user, CancellationToken token)
    {
        if (My)
        {
            return await Read(db, $"SHOW GRANTS FOR {Name(user)}", r => ParseGrant(S(r,0)), token);
        }
        // Own grants and those every role has through PUBLIC (grantee 0); an empty ACL means the built-in defaults.
        // A PUBLIC right cannot be revoked from one role, so it is listed without a target.
        return await Read(db, """
            WITH u AS (SELECT oid FROM pg_roles WHERE rolname=@v0),
            rights AS (
              SELECT 'DATABASE' kind, datname ns, '' obj, privilege_type priv, a.grantee = 0 pub FROM pg_database d,
                LATERAL aclexplode(coalesce(d.datacl, acldefault('d', d.datdba))) a, u
                WHERE a.grantee IN (u.oid, 0) AND NOT d.datistemplate
              UNION ALL SELECT 'SCHEMA',nspname,'',privilege_type,a.grantee = 0 FROM pg_namespace n,
                LATERAL aclexplode(coalesce(nspacl, acldefault('n', nspowner))) a,u WHERE a.grantee IN (u.oid, 0)
                AND nspname NOT LIKE 'pg\_%' AND nspname <> 'information_schema'
              UNION ALL SELECT 'TABLE',nspname,relname,privilege_type,a.grantee = 0 FROM pg_class c
                JOIN pg_namespace n ON n.oid=c.relnamespace, LATERAL aclexplode(c.relacl) a,u
                WHERE a.grantee IN (u.oid, 0) AND relkind IN ('r','v','m','p','f')
                AND nspname NOT LIKE 'pg\_%' AND nspname <> 'information_schema')
            SELECT kind,ns,obj,string_agg(priv,', ' ORDER BY priv),pub FROM rights GROUP BY kind,ns,obj,pub ORDER BY 1,2,3,5
            """, r => {
                var t = new GrantTarget(S(r,0), S(r,1), S(r,2));
                return r[4] is true ? new Permission(t + "  (PUBLIC)", S(r,3), null) : new Permission(t.ToString(), S(r,3), t);
            }, token, user.Name);
    }

    static Permission ParseGrant(string raw)
    {
        // Older servers may append authentication hashes.
        raw = Regex.Split(raw, @" IDENTIFIED ", RegexOptions.IgnoreCase)[0];
        var m = Regex.Match(raw, @"^GRANT (.+?) ON ((?:\x60(?:[^\x60]|\x60\x60)*\x60|\*)\.(?:\x60(?:[^\x60]|\x60\x60)*\x60|\*)) TO ");
        if (!m.Success) return new("", raw, null, raw);
        string obj = m.Groups[2].Value;
        var names = Regex.Matches(obj, @"\x60((?:[^\x60]|\x60\x60)*)\x60")
            .Select(x => x.Groups[1].Value.Replace("\x60\x60","\x60")).ToArray();
        GrantTarget target = names.Length switch {
            0 => new("SERVER"), 1 => new("DATABASE", names[0]), _ => new("TABLE", names[0], names[1])
        };
        return new(obj, m.Groups[1].Value, target, raw);
    }

    string Literal(string value)
    {
        if (value.Contains('\0')) throw new ArgumentException(Lang.T("Invalid value."));
        var text = SqlLiteral.Text(Engine.PostgreSQL, value);
        if (!value.Contains('\\')) return text;
        return (My ? "" : "E") + text.Replace("\\", "\\\\");
    }

    // MySQL takes user and host as identifiers too; backticks read the same whatever NO_BACKSLASH_ESCAPES says.
    string Name(Account u) => My && !u.Role ? $"{p.Quote(u.Name)}@{p.Quote(u.Host)}" : p.Quote(u.Name);

    public AdminSql Password(Account u, string password, bool create, bool login = true,
        bool createDb = false, bool createRole = false, bool super = false, bool tls = false)
    {
        if (u.Role) throw new InvalidOperationException(Lang.T("A role has no password."));
        string prefix = (create ? "CREATE " : "ALTER ") + (My ? "USER " : "ROLE ") + Name(u);
        if (!My && create) prefix += login ? " LOGIN" : " NOLOGIN";
        prefix += My ? " IDENTIFIED BY " : " PASSWORD ";
        string suffix = My ? (tls ? " REQUIRE SSL" : "") :
            (createDb ? " CREATEDB" : "") + (createRole ? " CREATEROLE" : "") + (super ? " SUPERUSER" : "");
        return new(prefix + Literal(password) + suffix + ";", prefix + "'••••••'" + suffix + ";");
    }

    public AdminSql Drop(Account u) => new($"DROP {(My && !u.Role ? "USER" : "ROLE")} {Name(u)};");

    public string[] Options(GrantTarget t) => (My ? t.Kind switch {
        "TABLE" => "SELECT INSERT UPDATE DELETE CREATE DROP ALTER INDEX REFERENCES TRIGGER",
        _ => "SELECT INSERT UPDATE DELETE CREATE DROP ALTER INDEX EXECUTE REFERENCES TRIGGER"
    } : t.Kind switch {
        "DATABASE" => "CONNECT CREATE TEMPORARY", "SCHEMA" => "USAGE CREATE",
        _ => "SELECT INSERT UPDATE DELETE TRUNCATE REFERENCES TRIGGER"
    }).Split(' ').Append("ALL PRIVILEGES").ToArray();

    public AdminSql Grant(Account user, GrantTarget t, string[] rights, bool revoke = false,
        bool option = false, bool defaults = false)
    {
        if (rights.Length == 0 || rights.Except(Options(t)).Any()) throw new ArgumentException(nameof(rights));
        if (LockedTarget(t)) throw new InvalidOperationException(Lang.T("Read-only"));
        // MySQL database-level grants interpret % and _ as wildcards even in quoted names.
        var schema = p.Quote(My && t.Kind == "DATABASE" && !revoke
            ? t.Schema.Replace("\\","\\\\").Replace("_","\\_").Replace("%","\\%") : t.Schema);
        var obj = t.Kind switch {
            "SERVER" when My => "*.*",
            "DATABASE" => My ? schema + ".*" : "DATABASE " + schema,
            "SCHEMA" when !My => "SCHEMA " + schema,
            "TABLE" => schema + "." + p.Quote(t.Table),
            "ALL TABLES" when !My => "ALL TABLES IN SCHEMA " + schema,
            _ => throw new ArgumentException(nameof(t))
        };
        string prefix = (revoke ? "REVOKE " : "GRANT ") + string.Join(", ", rights) + " ON ";
        string suffix = (revoke ? " FROM " : " TO ") + Name(user) + (option && !revoke ? " WITH GRANT OPTION" : "") + ";";
        var sql = prefix + obj + suffix;
        // PostgreSQL checks USAGE on the schema before any table right; without it the grant reads as done but does nothing.
        if (!My && !revoke && t.Kind is "TABLE" or "ALL TABLES" && t.Schema != "public")
            sql = $"GRANT USAGE ON SCHEMA {schema} TO {Name(user)};\n" + sql;
        if (defaults && t.Kind == "ALL TABLES")
            sql += $"\nALTER DEFAULT PRIVILEGES IN SCHEMA {schema} {prefix}TABLES{suffix}";
        return new(sql);
    }

    public async Task Apply(DbConnection db, AdminSql sql, LogOperation log, CancellationToken token)
    {
        if (Locked) throw new InvalidOperationException(Lang.T("Read-only"));
        using var cmd = db.CreateCommand();
        // A password literal escapes its backslashes; NO_BACKSLASH_ESCAPES would keep them doubled, so it is off for this statement.
        string? mode = null;
        if (My && sql.Sql.Contains('\\'))
        {
            cmd.CommandText = "SELECT @@SESSION.sql_mode";
            string current = (await cmd.ExecuteScalarAsync(token))?.ToString() ?? "";
            if (current.Contains("NO_BACKSLASH_ESCAPES", StringComparison.OrdinalIgnoreCase))
            {
                mode = current;
                await SetMode(string.Join(",", current.Split(',').Where(m => !m.Equals("NO_BACKSLASH_ESCAPES", StringComparison.OrdinalIgnoreCase))), token);
            }
        }
        cmd.CommandText = sql.Sql;
        var clock = Stopwatch.StartNew();
        try { await cmd.ExecuteNonQueryAsync(token); }
        catch (Exception ex) when (sql.Sql != sql.Display && ex is not OperationCanceledException)
        {
            string code = ex switch {
                MySqlConnector.MySqlException my => my.Number.ToString(),
                Npgsql.PostgresException pg => pg.SqlState,
                _ => ex.GetType().Name
            };
            throw new InvalidOperationException(Lang.T("Password operation failed ({0}).", code));
        }
        finally
        {
            log.Statement(sql.Display, clock.Elapsed, null);
            // A failed restore (a dropped connection) must not hide the statement's own error.
            if (mode != null)
                try { await SetMode(mode, CancellationToken.None); }
                catch (DbException ex) { log.Add(LogKind.Warning, Lang.T("Could not restore sql_mode: {0}", ex.Message)); }
        }

        async Task SetMode(string value, CancellationToken ct)
        {
            using var set = db.CreateCommand();
            set.CommandText = "SET SESSION sql_mode = " + TableSql.Parameter(set, value).ParameterName;
            await set.ExecuteNonQueryAsync(ct);
        }
    }
}
