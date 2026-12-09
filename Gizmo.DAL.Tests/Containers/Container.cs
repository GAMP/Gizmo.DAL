using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Configuration;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

namespace Gizmo.DAL.Tests.Containers;

public static class Container
{
    public static async Task<CreationResult<T>> Start<T>() where T : DockerContainer, IDatabaseContainer => typeof(T) switch
    {
        Type t when t == typeof(PostgreSqlContainer) => await CreatePgSql() as CreationResult<T>,
        Type t when t == typeof(MsSqlContainer) => await CreateMsSql() as CreationResult<T>,
        _ => throw new NotSupportedException($"Database type {typeof(T)} is not supported.")
    }
    ?? throw new InvalidOperationException($"Failed to create container of type {typeof(T)}.");

    public static async Task Stop(DockerContainer? container)
    {
        if (container is not null)
        {
            await container.StopAsync();
            await container.DisposeAsync();
        }
    }

    private static Configuration CreateConfiguration(string section) => new ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
        .Build()
        .GetSection(section)
        .Get<Configuration>();

    private static async Task<T> Start<B, T>(B containerBuilder)
         where B : IContainerBuilder<B, T>
         where T : DockerContainer, IDatabaseContainer
    {
        // Disposable current-schema harness: containers never bind-mount a host backup source.
        // Per-test databases and the optional ticker schema are created inside the container from
        // the current EF model, so the harness reads or writes no host backup directory or data.
        var container = containerBuilder.Build();
        await container.StartAsync();
        return container;
    }

    private static async Task<CreationResult<PostgreSqlContainer>> CreatePgSql()
    {
        // PostgreSQL backup/restore runs host pg_dump/pg_restore; resolve the client tools up front.
        EnsureClientToolsOnPath();

        var configuration = CreateConfiguration("PostgreSql");

        var containerBuilder = new PostgreSqlBuilder()
           .WithUsername(configuration.User)
           .WithImage(configuration.Image)
           .WithPassword(configuration.Password);

        var container = await Start<PostgreSqlBuilder, PostgreSqlContainer>(containerBuilder);

        return new CreationResult<PostgreSqlContainer>(container);
    }

    private static async Task<CreationResult<MsSqlContainer>> CreateMsSql()
    {
        var configuration = CreateConfiguration("MsSql");

        var containerBuilder = new MsSqlBuilder()
            .WithEnvironment("MSSQL_PID", "Developer")
            .WithEnvironment("MSSQL_AGENT_ENABLED", "true")
            .WithImage(configuration.Image)
            .WithPassword(configuration.Password);

        var container = await Start<MsSqlBuilder, MsSqlContainer>(containerBuilder);
        return new CreationResult<MsSqlContainer>(container);
    }

    private const string PostgreSqlClientRoot = @"C:\Program Files\PostgreSQL";

    /// <summary>
    /// Prepends the bin directory of the highest installed PostgreSQL version to the process PATH
    /// when the client tools (pg_dump, pg_restore) are not already resolvable.
    /// </summary>
    /// <exception cref="InvalidOperationException">The client tools are not resolvable afterwards.</exception>
    private static void EnsureClientToolsOnPath()
    {
        if (IsClientToolOnPath("pg_dump.exe") && IsClientToolOnPath("pg_restore.exe"))
            return;

        var binDirectory = FindHighestVersionClientBinDirectory();
        if (binDirectory is not null)
        {
            // Prepend so the installer's matching pg_dump/pg_restore pair wins over unrelated entries.
            Environment.SetEnvironmentVariable("PATH", binDirectory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
        }

        if (!IsClientToolOnPath("pg_dump.exe") || !IsClientToolOnPath("pg_restore.exe"))
            throw new InvalidOperationException("PostgreSQL client tools (pg_dump, pg_restore) are required but were not found on PATH or under the default PostgreSQL installation (C:\\Program Files\\PostgreSQL\\<version>\\bin).");
    }

    private static bool IsClientToolOnPath(string fileName) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(directory => File.Exists(Path.Combine(directory, fileName)));

    private static string? FindHighestVersionClientBinDirectory()
    {
        if (!Directory.Exists(PostgreSqlClientRoot))
            return null;

        var versionDirectories = Directory.GetDirectories(PostgreSqlClientRoot)
            .Select(static path => Path.GetFileName(path))
            .Where(static name => int.TryParse(name, out _))
            .OrderByDescending(static name => int.Parse(name, CultureInfo.InvariantCulture));

        foreach (var versionDirectory in versionDirectories)
        {
            var binDirectory = Path.Combine(PostgreSqlClientRoot, versionDirectory, "bin");
            if (File.Exists(Path.Combine(binDirectory, "pg_restore.exe")))
                return binDirectory;
        }

        return null;
    }
}
