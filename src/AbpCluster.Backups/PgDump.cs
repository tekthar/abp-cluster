using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace AbpCluster.Backups;

/// <summary>
/// How a run calls <c>pg_dump</c>: <c>Backup:PgDump</c> (<c>pg_dump</c> on the path by default), after any
/// <c>Backup:PgDumpArguments</c> (a wrapper's, as one that runs it in a database container), in the custom format to its
/// standard output. The connection goes in the environment (<c>PGHOST</c>, <c>PGPASSWORD</c>...), so the password is
/// never in a command line another process can read.
/// </summary>
public static class PgDump
{
    public static ProcessStartInfo StartInfo(IConfiguration configuration, string connectionString, string section = BackupsOptions.DefaultSection)
    {
        NpgsqlConnectionStringBuilder c = new(connectionString);
        ProcessStartInfo start = new(configuration[$"{section}:PgDump"] is { Length: > 0 } command ? command : "pg_dump")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string argument in configuration.GetSection($"{section}:PgDumpArguments").Get<string[]>() ?? [])
        {
            start.ArgumentList.Add(argument);
        }

        foreach (string argument in new[] { "--format=custom", "--no-owner", "--no-privileges" })
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["PGHOST"] = c.Host ?? "localhost";
        start.Environment["PGPORT"] = c.Port.ToString(CultureInfo.InvariantCulture);
        start.Environment["PGDATABASE"] = c.Database ?? "";
        start.Environment["PGUSER"] = c.Username ?? "";
        if (c.Password is { Length: > 0 } password)
        {
            start.Environment["PGPASSWORD"] = password;
        }

        if (c.SslMode != SslMode.Prefer)
        {
            start.Environment["PGSSLMODE"] = c.SslMode switch
            {
                SslMode.Disable => "disable",
                SslMode.Allow => "allow",
                SslMode.Require => "require",
                SslMode.VerifyCA => "verify-ca",
                SslMode.VerifyFull => "verify-full",
                _ => "prefer",
            };
        }

        return start;
    }
}
