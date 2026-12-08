using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using FluentMigrator;
using FluentMigrator.Runner;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ImdbRatingsNg;

/// <summary>
/// Applies ordered FluentMigrator migrations together with their version history in one transaction.
/// Callers serialize schema changes with the database update and read locks.
/// </summary>
internal static class DatabaseMigrations
{
    private static readonly HashSet<long> Versions = typeof(DatabaseMigrations).Assembly.GetTypes()
        .Where(type => typeof(Migration).IsAssignableFrom(type))
        .SelectMany(type => type.GetCustomAttributes<MigrationAttribute>())
        .Select(attribute => attribute.Version)
        .ToHashSet();

    internal static bool Upgrade(SqliteConnection connection, ILogger logger, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsCurrent(connection))
        {
            return false;
        }

        using var services = new ServiceCollection()
            .AddFluentMigratorCore()
            .ConfigureRunner(builder => builder.AddSQLite()
                .WithGlobalConnectionString(connection.ConnectionString)
                .ScanIn(typeof(DatabaseMigrations).Assembly).For.Migrations())
            .AddLogging(builder => builder.AddProvider(new MigrationLoggerProvider(logger)))
            .BuildServiceProvider();
        using var scope = services.CreateScope();
        var runner = scope.ServiceProvider.GetRequiredService<IMigrationRunner>();
        using var transaction = runner.BeginScope();
        runner.ValidateVersionOrder();
        cancellationToken.ThrowIfCancellationRequested();
        var versionLoader = scope.ServiceProvider.GetRequiredService<IVersionLoader>();
        // MigrateUp() in FluentMigrator 8.0.1 validates the connection by rolling back
        // the current transaction. ApplyMigrationUp preserves our outer atomic scope.
        var migrationRunner = (MigrationRunner)runner;
        foreach (var migration in runner.MigrationLoader.LoadMigrations().OrderBy(item => item.Key))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!versionLoader.VersionInfo.HasAppliedMigration(migration.Key))
            {
                migrationRunner.ApplyMigrationUp(migration.Value, useTransaction: true);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        transaction.Complete();
        return true;
    }

    private static bool IsCurrent(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='VersionInfo'";
        if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            return false;
        }

        command.CommandText = "SELECT Version FROM VersionInfo";
        using var reader = command.ExecuteReader();
        var applied = new HashSet<long>();
        while (reader.Read())
        {
            applied.Add(reader.GetInt64(0));
        }

        if (!applied.IsSubsetOf(Versions))
        {
            throw new NotSupportedException("The IMDb database contains unknown migrations. Use a plugin version that supports its schema.");
        }

        return applied.SetEquals(Versions);
    }

    private sealed class MigrationLoggerProvider(ILogger logger) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => logger;

        public void Dispose()
        {
        }
    }
}
