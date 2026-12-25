using System.Security.Cryptography;
using System.Text.RegularExpressions;
using ACopy.Api.Data;

namespace ACopy.Api.Engines;

/// <summary>How to check a backup by loading it into a throwaway container of the database's own image.</summary>
public class VerifyPlan
{
    /// <summary>Environment of the throwaway container (a random root password, an empty database to load into).</summary>
    public Dictionary<string, string> Env { get; init; } = [];
    /// <summary>Command for the image's entrypoint; null = the image's default.</summary>
    public IReadOnlyList<string>? Cmd { get; init; }
    /// <summary>Replaces the image's entrypoint (no database server needed).</summary>
    public IReadOnlyList<string>? Entrypoint { get; init; }
    /// <summary>Exits 0 once the server accepts connections; null = nothing to wait for.</summary>
    public IReadOnlyList<string>? Ready { get; init; }
    public required IReadOnlyList<string> Load { get; init; }
    /// <summary>Prints what arrived, for the log.</summary>
    public IReadOnlyList<string>? Count { get; init; }
    /// <summary>Environment of the commands above (passwords).</summary>
    public Dictionary<string, string> ExecEnv { get; init; } = [];
    /// <summary>The tool carries on after errors: judge by its stderr (<see cref="VerifyPlans.PostgresErrors"/>) too.</summary>
    public bool ErrorsInStderr { get; init; }
}

public static partial class VerifyPlans
{
    /// <summary>Why this database's backups cannot be verified, or null when they can.</summary>
    public static string? UnsupportedReason(BackupTarget t) => t.Engine switch
    {
        Engine.Sqlite => null, // checked inside ACopy
        Engine.SqlServer or Engine.Custom => $"{EngineCatalog.Get(t.Engine).Label} backups cannot be verified automatically.",
        _ when string.IsNullOrWhiteSpace(t.ContainerName) => "Verification starts a throwaway container from the database container's image — pick the container in the configuration first.",
        _ => null,
    };

    /// <param name="file">Path of the plain dump inside the throwaway container.</param>
    public static VerifyPlan Build(BackupTarget t, Credentials c, string image, string file)
    {
        var password = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var db = c.Database;
        switch (t.Engine)
        {
            case Engine.PostgreSql:
            {
                // The same superuser name as the original, so that ownership and grants find their role
                var user = string.IsNullOrEmpty(c.User) ? "postgres" : c.User;
                var env = new Dictionary<string, string>
                {
                    ["POSTGRES_USER"] = user, ["POSTGRES_PASSWORD"] = password,
                    ["POSTGRESQL_USERNAME"] = user, ["POSTGRESQL_PASSWORD"] = password,
                };
                if (!string.IsNullOrEmpty(db)) { env["POSTGRES_DB"] = db; env["POSTGRESQL_DATABASE"] = db; }
                string[] psql = ["psql", "-w", "-X", "-q", "-U", user, "-d", string.IsNullOrEmpty(db) ? "postgres" : db];
                return new()
                {
                    Env = env,
                    ExecEnv = new() { ["PGPASSWORD"] = password },
                    // Over TCP: the image's set-up phase runs a temporary server that only listens on the unix socket
                    Ready = ["pg_isready", "-h", "127.0.0.1", "-U", user],
                    Load = [.. psql, "-f", file],
                    ErrorsInStderr = true,
                    Count = [.. psql, "-At", "-c", string.IsNullOrEmpty(db)
                        ? "select count(*) || ' databases' from pg_database where not datistemplate"
                        : "select count(*) || ' tables' from pg_stat_user_tables"],
                };
            }
            case Engine.MySql:
            case Engine.MariaDb:
            {
                var env = new Dictionary<string, string> { ["MYSQL_ROOT_PASSWORD"] = password, ["MARIADB_ROOT_PASSWORD"] = password };
                if (!string.IsNullOrEmpty(db)) { env["MYSQL_DATABASE"] = db; env["MARIADB_DATABASE"] = db; }
                const string client = """
                    C=$(command -v mariadb || command -v mysql) || { echo "neither mariadb nor mysql found in the image" >&2; exit 127; }
                    """;
                return new()
                {
                    Env = env,
                    Cmd = Bitnami(image) ? null : ["--performance-schema=OFF", "--innodb-buffer-pool-size=128M"],
                    ExecEnv = new() { ["MYSQL_PWD"] = password },
                    Ready = ["sh", "-c", client + "\nexec \"$C\" -h127.0.0.1 --protocol=TCP -uroot -e 'select 1'"],
                    Load = ["sh", "-c", client + "\nF=$1; shift; exec \"$C\" -uroot \"$@\" < \"$F\"", "sh", file, .. string.IsNullOrEmpty(db) ? Array.Empty<string>() : [db]],
                    // A dump of every database brings its own root password along, so only count for a single one
                    Count = string.IsNullOrEmpty(db) ? null
                        : ["sh", "-c", client + "\nexec \"$C\" -uroot -N -e \"select concat(count(*), ' tables') from information_schema.tables where table_schema = database()\" \"$1\"", "sh", db],
                };
            }
            case Engine.MongoDb:
                return new()
                {
                    // No root user: the server then needs no set-up phase and no login. Nothing can reach it (no network).
                    Env = new() { ["ALLOW_EMPTY_PASSWORD"] = "yes" },
                    Cmd = Bitnami(image) ? null : ["--wiredTigerCacheSizeGB", "0.25"],
                    Ready = ["sh", "-c", "C=$(command -v mongosh || command -v mongo) || exit 127; exec \"$C\" --quiet --eval 'db.runCommand({ping:1}).ok'"],
                    Load = ["mongorestore", $"--archive={file}", "--drop", "--quiet", "--numParallelCollections=1", "--stopOnError"],
                    Count = ["sh", "-c", """
                        C=$(command -v mongosh || command -v mongo) || exit 0
                        exec "$C" --quiet --eval 'var n = 0; db.adminCommand({listDatabases:1}).databases.forEach(function(d) { if (["admin","config","local"].indexOf(d.name) < 0) n += db.getSiblingDB(d.name).getCollectionNames().length }); print(n + " collections")'
                        """],
                };
            case Engine.Redis:
                return new()
                {
                    Entrypoint = ["sleep", "3600"],
                    Load = ["sh", "-c", """
                        C=$(command -v redis-check-rdb || command -v valkey-check-rdb || command -v keydb-check-rdb) || { echo "no redis-check-rdb in the image" >&2; exit 127; }
                        exec "$C" "$1"
                        """, "sh", file],
                };
            default:
                throw new InvalidOperationException(UnsupportedReason(t) ?? $"{t.Engine} cannot be verified");
        }
    }

    /// <summary>
    /// The errors psql reported that mean data did not load. Roles that only exist on the original server (a dump of
    /// one database does not include them), or that the empty server already has, do not matter here.
    /// </summary>
    public static List<string> PostgresErrors(string stderr) =>
        stderr.Split('\n', StringSplitOptions.TrimEntries)
            .Where(l => ErrorLine().IsMatch(l) && !RoleError().IsMatch(l))
            .ToList();

    private static bool Bitnami(string image) => image.Contains("bitnami", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\b(ERROR|FATAL|PANIC):\s")]
    private static partial Regex ErrorLine();

    [GeneratedRegex("""ERROR:\s+(role ".*" (does not exist|already exists)|current user cannot be dropped)""")]
    private static partial Regex RoleError();
}
