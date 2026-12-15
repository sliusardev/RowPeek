using System.Text.Json;
using System.Text.Json.Nodes;

namespace RowPeek;

internal enum ImportStatus { New, Exists, Renamed }
internal sealed record ImportCandidate(Profile Profile, ImportStatus Status, string OriginalName, string? Note)
{
    /// TLS files the profile names that are not on this computer (network paths are never probed, so listed too).
    public IReadOnlyList<string> MissingTls { get; init; } = [];
}
internal sealed record ImportPlan(List<ImportCandidate> Items, bool Newer);

internal static class ConnectionTransfer
{
    private const string Format = "rowpeek-connections";

    private static Profile WithoutSecrets(Profile profile)
    {
        if (profile.DriverParameters is not { } parameters) return profile;
        var safe = new Dictionary<string, string>();
        foreach (var (key, value) in parameters)
        {
            var canonical = DriverParameters.Canonical(profile.Engine, key) ?? key;
            if (canonical.Contains("password", StringComparison.OrdinalIgnoreCase)
                || canonical.Equals("pwd", StringComparison.OrdinalIgnoreCase)
                // Lets a server read local files; a shared file must not switch it on unnoticed.
                || canonical.Replace(" ", "").Equals("AllowLoadLocalInfile", StringComparison.OrdinalIgnoreCase)) continue;
            if (value == null) throw new FormatException();
            // Unknown or reserved keys are skipped when connecting too; a stale one must not block the whole file.
            if (DriverParameters.Problem(profile.Engine, key, value) == null) safe.Add(key, value);
        }
        return profile with { DriverParameters = safe };
    }

    public static string Export(IEnumerable<Profile> profiles, bool includeSsh)
    {
        var connections = profiles.Select(p =>
        {
            var node = JsonSerializer.SerializeToNode(WithoutSecrets(includeSsh ? p : p with { Ssh = null }))!.AsObject();
            node.Remove(nameof(Profile.Id));
            return node;
        });
        return JsonSerializer.Serialize(new { format = Format, version = 1, exported = DateTimeOffset.Now, connections },
            new JsonSerializerOptions { WriteIndented = true });
    }

    /// A connections file holds a few kilobytes per connection; anything past this is not one and is not read into memory.
    internal const int MaxFileMegabytes = 4;

    public static async Task<string> ReadFile(Stream stream, CancellationToken token = default)
    {
        var buffer = new byte[MaxFileMegabytes * 1024 * 1024 + 1];
        int total = 0, read;
        while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), token)) > 0) total += read;
        if (total == buffer.Length)
            throw new InvalidOperationException(Lang.T("The file is larger than {0} MB, so it is not a RowPeek connections file.", MaxFileMegabytes));
        using var reader = new StreamReader(new MemoryStream(buffer, 0, total));
        return await reader.ReadToEndAsync(token);
    }

    public static ImportPlan Plan(string json, IReadOnlyList<Profile> existing)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.GetProperty("format").GetString() != Format ||
                !root.GetProperty("version").TryGetInt32(out int version) || version < 1) throw new FormatException();

            var known = existing.ToList();
            var names = existing.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var items = new List<ImportCandidate>();
            foreach (var element in root.GetProperty("connections").EnumerateArray())
            {
                var p = element.Deserialize<Profile>() ?? throw new FormatException();
                if (!element.TryGetProperty(nameof(Profile.Engine), out _) || !Enum.IsDefined(p.Engine)
                    || string.IsNullOrWhiteSpace(p.Name) || p.Database == null || p.User == null || p.Host == null
                    || (p.Engine == Engine.SQLite ? string.IsNullOrWhiteSpace(p.Database)
                        : string.IsNullOrWhiteSpace(p.Host) || p.Port is < 1 or > 65535)
                    || p.Ssh is { } ssh && (string.IsNullOrWhiteSpace(ssh.Host) || ssh.User == null || ssh.Port is < 1 or > 65535)
                    || p.ReadOnlySchemas?.Any(x => x == null) == true || p.ConnectTimeout is < 1 or > 600 || p.QueryTimeout is < 0 or > 86400
                    || !Enum.IsDefined(p.Color) || !Enum.IsDefined(p.Tier) || p.Safety is { } mode && !Enum.IsDefined(mode))
                    throw new FormatException();
                p = WithoutSecrets(p) with { Id = Guid.NewGuid() };
                string original = p.Name;
                if (known.Any(other => SameServer(p, other)))
                {
                    items.Add(new(p, ImportStatus.Exists, original, null));
                    continue;
                }
                for (int suffix = 2; !names.Add(p.Name); suffix++)
                    p = p with { Name = $"{original} ({suffix})" };
                known.Add(p);
                static bool Missing(string? path) => !string.IsNullOrWhiteSpace(path) && (IsNetworkPath(path) || !File.Exists(path));
                var key = p.Ssh?.KeyFile;
                items.Add(new(p, p.Name == original ? ImportStatus.New : ImportStatus.Renamed, original, Missing(key) ? key : null)
                {
                    MissingTls = p.Remote ? new[] { p.TlsCa, p.TlsCert, p.TlsKey }.Where(Missing).Select(f => f!).ToList() : []
                });
            }
            return new(items, version > 1);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            throw new FormatException(null, ex);
        }
    }

    /// UNC paths are never probed: touching \\host\share sends the Windows login hash to that host.
    public static bool IsNetworkPath(string path) =>
        path.Length > 1 && path[0] is '\\' or '/' && path[1] is '\\' or '/';

    public static bool SameServer(Profile a, Profile b) =>
        a.Engine == b.Engine && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
        && a.Port == b.Port && a.User == b.User && a.Database == b.Database
        && string.Equals(a.Ssh?.Host, b.Ssh?.Host, StringComparison.OrdinalIgnoreCase)
        && a.Ssh?.Port == b.Ssh?.Port && a.Ssh?.User == b.Ssh?.User;
}
