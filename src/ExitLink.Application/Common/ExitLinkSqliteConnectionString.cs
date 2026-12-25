using Microsoft.Data.Sqlite;

namespace ExitLink.Application.Common;

public static class ExitLinkSqliteConnectionString
{
    public static string Resolve(string connectionString, string basePath)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString);
        if (ShouldResolve(builder.DataSource))
            builder.DataSource = Path.GetFullPath(Path.Combine(basePath, builder.DataSource));

        // WAL already allows concurrent readers. SQLite explicitly discourages combining
        // WAL with shared-cache mode because it changes locking semantics and adds contention.
        builder.Cache = SqliteCacheMode.Default;
        builder.ForeignKeys = true;
        builder.DefaultTimeout = Math.Max(30, builder.DefaultTimeout);
        return builder.ToString();
    }

    private static bool ShouldResolve(string dataSource)
        => !string.IsNullOrWhiteSpace(dataSource)
           && !Path.IsPathRooted(dataSource)
           && !string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase)
           && !dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase);
}
