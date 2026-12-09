using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using DotNet.Testcontainers.Containers;
using Gizmo.DAL.Contexts;
using Gizmo.DAL.Extensions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Gizmo.DAL.Tests.Extensions.Database.DdlExtensions;

/// <summary>
/// Implementation of the backup/restore container tests; provider differences stay behind small
/// per-<see cref="DatabaseType"/> helpers so the test bodies are shared.
/// </summary>
public static class BackupRestoreTestsImpl
{
    private const string SentinelTable = "restore_sentinel";
    private const string TargetOnlyTable = "restore_target_only";

    public static async Task Restore_NewTargetName_RestoresRowsAndPreservesSource(DatabaseType dbType, DockerContainer container)
    {
        const string sourceDatabase = "bkr_nt_src";
        const string targetDatabase = "bkr_nt_new";
        var backupPath = CreateBackupPath(dbType, sourceDatabase);

        try
        {
            await CreateDatabaseAsync(dbType, container, sourceDatabase);
            await CreateSentinelTableAsync(dbType, container, sourceDatabase);
            await InsertSentinelRowsAsync(dbType, container, sourceDatabase, "SRC", 3);

            await using (var source = CreateFacade(dbType, container, sourceDatabase))
            {
                await source.Database.Backup(backupPath);
            }

            await using (var target = CreateFacade(dbType, container, targetDatabase))
                await target.Database.Restore(backupPath);

            ClearConnectionPools(dbType);

            Assert.Equal(Codes("SRC", 3), await ReadSentinelCodesAsync(dbType, container, targetDatabase));
            Assert.Equal(Codes("SRC", 3), await ReadSentinelCodesAsync(dbType, container, sourceDatabase));
            await AssertRestoredNewTargetAsync(dbType, container, sourceDatabase, targetDatabase);
        }
        finally
        {
            await CleanupAsync(dbType, container, backupPath, sourceDatabase, targetDatabase);
        }
    }

    public static async Task Restore_ExistingTarget_ReplacesData(DatabaseType dbType, DockerContainer container)
    {
        const string database = "bkr_er_db";
        var backupPath = CreateBackupPath(dbType, database);

        try
        {
            await CreateDatabaseAsync(dbType, container, database);
            await CreateSentinelTableAsync(dbType, container, database);
            await InsertSentinelRowsAsync(dbType, container, database, "SRC", 3);

            await using (var db = CreateFacade(dbType, container, database))
                await db.Database.Backup(backupPath);

            await MutateTargetAsync(dbType, container, database);

            await using (var db = CreateFacade(dbType, container, database))
                await db.Database.Restore(backupPath);

            ClearConnectionPools(dbType);

            Assert.Equal(Codes("SRC", 3), await ReadSentinelCodesAsync(dbType, container, database));
            Assert.False(await TableExistsAsync(dbType, container, database, TargetOnlyTable), "Target-only table must not survive the restore.");
            await AssertTargetUsableAsync(dbType, container, database);
            await AssertNoRestoreLeftoversAsync(dbType, container, database);
        }
        finally
        {
            await CleanupAsync(dbType, container, backupPath, database);
        }
    }

    public static async Task Restore_TruncatedBackup_ThrowsAndPreservesTarget(DatabaseType dbType, DockerContainer container)
    {
        const string database = "bkr_tb_db";
        var backupPath = CreateBackupPath(dbType, database);

        try
        {
            await CreateDatabaseAsync(dbType, container, database);
            await CreateSentinelTableAsync(dbType, container, database);
            await InsertSentinelRowsAsync(dbType, container, database, "SRC", 3);

            await using (var db = CreateFacade(dbType, container, database))
                await db.Database.Backup(backupPath);

            await MutateTargetAsync(dbType, container, database);
            await TruncateBackupAsync(dbType, container, backupPath);

            await using (var db = CreateFacade(dbType, container, database))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => db.Database.Restore(backupPath));
            }

            // Neither validation nor the failed restore may have touched the live database.
            Assert.Equal(Codes("MUT", 2), await ReadSentinelCodesAsync(dbType, container, database));
            Assert.True(await TableExistsAsync(dbType, container, database, TargetOnlyTable), "Target-only table must stay intact.");
            await AssertTargetUsableAsync(dbType, container, database);
        }
        finally
        {
            await CleanupAsync(dbType, container, backupPath, database);
        }
    }

    public static async Task Restore_MissingBackupFile_ThrowsAndPreservesTarget(DatabaseType dbType, DockerContainer container)
    {
        const string database = "bkr_mf_db";
        var missingBackupPath = CreateBackupPath(dbType, "bkr_mf_missing");

        try
        {
            await CreateDatabaseAsync(dbType, container, database);
            await CreateSentinelTableAsync(dbType, container, database);
            await InsertSentinelRowsAsync(dbType, container, database, "SRC", 3);

            await using (var db = CreateFacade(dbType, container, database))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => db.Database.Restore(missingBackupPath));
            }

            Assert.Equal(Codes("SRC", 3), await ReadSentinelCodesAsync(dbType, container, database));
            await AssertTargetUsableAsync(dbType, container, database);
        }
        finally
        {
            await CleanupAsync(dbType, container, missingBackupPath, database);
        }
    }

    public static async Task Restore_SystemDatabaseNameMixedCase_RejectedBeforeChanges(DatabaseType dbType, DockerContainer container)
    {
        var systemDatabase = GetSystemDatabaseName(dbType);
        var missingBackupPath = CreateBackupPath(dbType, "bkr_sd_missing");

        // A missing backup path keeps the test safe even if the guard ever stopped firing,
        // because validation then fails before any restore runs.
        await using var context = CreateFacade(dbType, container, systemDatabase);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Database.Restore(missingBackupPath));

        Assert.Equal($"Cannot restore system database '{systemDatabase}'.", exception.InnerException?.Message);
    }

    public static async Task Restore_ExistingTarget_MaxLengthName_ReplacesWithoutLeftovers(DatabaseType dbType, DockerContainer container)
    {
        const string sourceDatabase = "bkr_ml_src";
        var backupPath = CreateBackupPath(dbType, sourceDatabase);
        // 63 ASCII bytes is the PostgreSQL identifier limit: the temporary scratch/old names for
        // this target only fit when they are clamped instead of appended.
        var targetDatabase = "bkr_ml_" + new string('n', 63 - "bkr_ml_".Length);
        Assert.Equal(63, Encoding.UTF8.GetByteCount(targetDatabase));

        try
        {
            await CreateDatabaseAsync(dbType, container, sourceDatabase);
            await CreateSentinelTableAsync(dbType, container, sourceDatabase);
            await InsertSentinelRowsAsync(dbType, container, sourceDatabase, "SRC", 3);

            await using (var source = CreateFacade(dbType, container, sourceDatabase))
                await source.Database.Backup(backupPath);

            await CreateDatabaseAsync(dbType, container, targetDatabase);
            await CreateSentinelTableAsync(dbType, container, targetDatabase);
            await InsertSentinelRowsAsync(dbType, container, targetDatabase, "MUT", 2);
            await ExecuteAsync(dbType, container, targetDatabase, $"CREATE TABLE {TableName(dbType, TargetOnlyTable)} (marker INT NOT NULL)");

            await using (var target = CreateFacade(dbType, container, targetDatabase))
                await target.Database.Restore(backupPath);

            ClearConnectionPools(dbType);

            Assert.Equal(Codes("SRC", 3), await ReadSentinelCodesAsync(dbType, container, targetDatabase));
            Assert.False(await TableExistsAsync(dbType, container, targetDatabase, TargetOnlyTable), "Target-only table must not survive the restore.");
            await AssertNoTemporaryDatabasesAsync(dbType, container);
        }
        finally
        {
            await CleanupAsync(dbType, container, backupPath, sourceDatabase, targetDatabase);
        }
    }

    public static async Task Restore_ImportFailingBackup_PreservesTargetWithoutLeftovers(DatabaseType dbType, DockerContainer container)
    {
        const string database = "bkr_if_db";
        var backupPath = CreateBackupPath(dbType, database);

        try
        {
            await CreateDatabaseAsync(dbType, container, database);
            await CreateSentinelTableAsync(dbType, container, database);
            await InsertSentinelRowsAsync(dbType, container, database, "SRC", 500, payloadLength: 200);

            await using (var db = CreateFacade(dbType, container, database))
                await db.Database.Backup(backupPath);

            await MutateTargetAsync(dbType, container, database);

            // Damage compressed data blocks in the middle of the archive; header and the TOC at
            // the end stay readable, so pg_restore --list passes but the data import fails.
            var size = new FileInfo(backupPath).Length;
            OverwriteFileBytes(backupPath, size * 9 / 20, 64);

            await AssertPgRestoreListSucceedsAsync(backupPath);

            await using (var db = CreateFacade(dbType, container, database))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => db.Database.Restore(backupPath));
            }

            Assert.Equal(Codes("MUT", 2), await ReadSentinelCodesAsync(dbType, container, database));
            Assert.True(await TableExistsAsync(dbType, container, database, TargetOnlyTable), "Target-only table must stay intact.");
            await AssertNoRestoreLeftoversAsync(dbType, container, database);
        }
        finally
        {
            await CleanupAsync(dbType, container, backupPath, database);
        }
    }

    private static string[] Codes(string prefix, int count) =>
        [.. Enumerable.Range(0, count).Select(i => $"{prefix}{i:D2}")];

    // Backup file location: SQL Server writes server-side paths inside its container, PostgreSQL
    // dumps are host files under %TEMP% (pg_dump and pg_restore run on the host).
    private static string CreateBackupPath(DatabaseType dbType, string baseName) => dbType switch
    {
        DatabaseType.MSSQL => $"/var/opt/mssql/data/{baseName}.bak",
        DatabaseType.POSTGRE => Path.Combine(Path.GetTempPath(), $"gizmo-dal-{baseName}-{Guid.NewGuid():N}.dump"),
        _ => throw new NotSupportedException($"Database type {dbType} is not supported."),
    };

    private static string GetSystemDatabaseName(DatabaseType dbType) => dbType switch
    {
        DatabaseType.MSSQL => "Master",
        DatabaseType.POSTGRE => "Postgres",
        _ => throw new NotSupportedException($"Database type {dbType} is not supported."),
    };

    private static string GetConnectionString(DatabaseType dbType, DockerContainer container) => dbType switch
    {
        DatabaseType.MSSQL => ((MsSqlContainer)container).GetConnectionString(),
        DatabaseType.POSTGRE => ((PostgreSqlContainer)container).GetConnectionString(),
        _ => throw new NotSupportedException($"Database type {dbType} is not supported."),
    };

    private static DbConnection OpenConnection(DatabaseType dbType, DockerContainer container, string database) => dbType switch
    {
        DatabaseType.MSSQL => new SqlConnection(new SqlConnectionStringBuilder(GetConnectionString(dbType, container)) { InitialCatalog = database }.ConnectionString),
        DatabaseType.POSTGRE => new NpgsqlConnection(new NpgsqlConnectionStringBuilder(GetConnectionString(dbType, container)) { Database = database }.ConnectionString),
        _ => throw new NotSupportedException($"Database type {dbType} is not supported."),
    };

    private static DbParameter CreateParameter(DatabaseType dbType, string name, object value) => dbType switch
    {
        DatabaseType.MSSQL => new SqlParameter(name, value),
        DatabaseType.POSTGRE => new NpgsqlParameter(name, value),
        _ => throw new NotSupportedException($"Database type {dbType} is not supported."),
    };

    private static DefaultDbContext CreateFacade(DatabaseType dbType, DockerContainer container, string database) => dbType switch
    {
        DatabaseType.MSSQL => new DefaultDbContext(new DbContextOptionsBuilder<DefaultDbContext>()
            .UseSqlServer(new SqlConnectionStringBuilder(GetConnectionString(dbType, container)) { InitialCatalog = database }.ConnectionString)
            .Options),
        DatabaseType.POSTGRE => new DefaultDbContext(new DbContextOptionsBuilder<DefaultDbContext>()
            .UseNpgsql(new NpgsqlConnectionStringBuilder(GetConnectionString(dbType, container)) { Database = database }.ConnectionString)
            .Options),
        _ => throw new NotSupportedException($"Database type {dbType} is not supported."),
    };

    private static string TableName(DatabaseType dbType, string table) => dbType switch
    {
        DatabaseType.MSSQL => $"dbo.{table}",
        DatabaseType.POSTGRE => table,
        _ => throw new NotSupportedException($"Database type {dbType} is not supported."),
    };

    private static string CreateSentinelTableSql(DatabaseType dbType) => dbType switch
    {
        DatabaseType.MSSQL => $"CREATE TABLE dbo.{SentinelTable} (id INT IDENTITY PRIMARY KEY, code NVARCHAR(40) NOT NULL, payload NVARCHAR(200) NOT NULL)",
        DatabaseType.POSTGRE => $"CREATE TABLE {SentinelTable} (id SERIAL PRIMARY KEY, code TEXT NOT NULL, payload TEXT NOT NULL)",
        _ => throw new NotSupportedException($"Database type {dbType} is not supported."),
    };

    private static Task CreateSentinelTableAsync(DatabaseType dbType, DockerContainer container, string database) =>
        ExecuteAsync(dbType, container, database, CreateSentinelTableSql(dbType));

    private static Task CreateDatabaseAsync(DatabaseType dbType, DockerContainer container, string database) => dbType switch
    {
        DatabaseType.MSSQL => CreateSqlServerDatabaseAsync(dbType, container, database),
        DatabaseType.POSTGRE => CreatePostgreSqlDatabaseAsync(dbType, container, database),
        _ => throw new NotSupportedException($"Database type {dbType} is not supported."),
    };

    private static async Task CreateSqlServerDatabaseAsync(DatabaseType dbType, DockerContainer container, string database)
    {
        try
        {
            await using var leftover = CreateFacade(dbType, container, database);
            await leftover.Database.Drop();
        }
        catch (InvalidOperationException)
        {
            // Database did not exist or was already removed.
        }

        await using var connection = OpenConnection(dbType, container, "master");
        await using var command = connection.CreateCommand();
        command.CommandText = $"CREATE DATABASE [{database}]";
        await connection.OpenAsync();
        await command.ExecuteNonQueryAsync();
    }

    private static async Task CreatePostgreSqlDatabaseAsync(DatabaseType dbType, DockerContainer container, string database)
    {
        // WITH (FORCE) removes a leftover database that still has open connections.
        await ExecuteAsync(dbType, container, "postgres",
            $"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE); CREATE DATABASE \"{database}\"");
    }

    private static async Task InsertSentinelRowsAsync(DatabaseType dbType, DockerContainer container, string database, string codePrefix, int rowCount, int payloadLength = 120)
    {
        await using var connection = OpenConnection(dbType, container, database);
        await connection.OpenAsync();
        for (var i = 0; i < rowCount; i++)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"INSERT INTO {TableName(dbType, SentinelTable)} (code, payload) VALUES (@code, @payload)";
            command.Parameters.Add(CreateParameter(dbType, "@code", $"{codePrefix}{i:D2}"));
            command.Parameters.Add(CreateParameter(dbType, "@payload", PseudoRandomPayload(payloadLength, i + 1)));
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task MutateTargetAsync(DatabaseType dbType, DockerContainer container, string database)
    {
        await ExecuteAsync(dbType, container, database, $"DELETE FROM {TableName(dbType, SentinelTable)}");
        await InsertSentinelRowsAsync(dbType, container, database, "MUT", 2);
        await ExecuteAsync(dbType, container, database, $"CREATE TABLE {TableName(dbType, TargetOnlyTable)} (marker INT NOT NULL)");
    }

    private static async Task<string[]> ReadSentinelCodesAsync(DatabaseType dbType, DockerContainer container, string database)
    {
        await using var connection = OpenConnection(dbType, container, database);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT code FROM {TableName(dbType, SentinelTable)} ORDER BY id";
        await connection.OpenAsync();
        await using var reader = await command.ExecuteReaderAsync();
        var codes = new List<string>();
        while (await reader.ReadAsync())
            codes.Add(reader.GetString(0));
        return [.. codes];
    }

    private static async Task ExecuteAsync(DatabaseType dbType, DockerContainer container, string database, string sql)
    {
        await using var connection = OpenConnection(dbType, container, database);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await connection.OpenAsync();
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ExecuteScalarAsync<T>(DatabaseType dbType, DockerContainer container, string database, string sql, params DbParameter[] parameters)
    {
        await using var connection = OpenConnection(dbType, container, database);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var parameter in parameters)
            command.Parameters.Add(parameter);
        await connection.OpenAsync();
        var result = await command.ExecuteScalarAsync();
        return (T)Convert.ChangeType(result!, typeof(T), CultureInfo.InvariantCulture);
    }

    private static async Task<bool> TableExistsAsync(DatabaseType dbType, DockerContainer container, string database, string tableName) => dbType switch
    {
        DatabaseType.MSSQL => await ExecuteScalarAsync<long>(dbType, container, database,
            "SELECT COUNT(*) FROM sys.tables WHERE name = @name",
            CreateParameter(dbType, "@name", tableName)) > 0,
        DatabaseType.POSTGRE => await ExecuteScalarAsync<bool>(dbType, container, database,
            "SELECT to_regclass(@name) IS NOT NULL",
            CreateParameter(dbType, "@name", tableName)),
        _ => throw new NotSupportedException($"Database type {dbType} is not supported."),
    };

    // Restore terminates the restored target's backends; pooled connections it killed must not be reused.
    private static void ClearConnectionPools(DatabaseType dbType)
    {
        if (dbType == DatabaseType.POSTGRE)
            NpgsqlConnection.ClearAllPools();
    }

    // Provider extras: SQL Server asserts the target stays online for normal use, PostgreSQL
    // asserts the restore swap left no temporary databases behind.
    private static Task AssertTargetUsableAsync(DatabaseType dbType, DockerContainer container, string database) => dbType switch
    {
        DatabaseType.MSSQL => AssertSqlServerMultiUserAsync(dbType, container, database),
        DatabaseType.POSTGRE => Task.CompletedTask,
        _ => throw new NotSupportedException($"Database type {dbType} is not supported."),
    };

    private static async Task AssertSqlServerMultiUserAsync(DatabaseType dbType, DockerContainer container, string database)
    {
        var userAccess = await ExecuteScalarAsync<string>(dbType, container, "master",
            "SELECT user_access_desc FROM sys.databases WHERE name = @name",
            CreateParameter(dbType, "@name", database));
        Assert.Equal("MULTI_USER", userAccess);
    }

    private static async Task AssertNoRestoreLeftoversAsync(DatabaseType dbType, DockerContainer container, string targetDatabase)
    {
        if (dbType != DatabaseType.POSTGRE)
            return;

        var pattern = $"{EscapeLike(targetDatabase)}\\_%";
        await using var connection = OpenConnection(dbType, container, "postgres");
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT datname FROM pg_database WHERE datname LIKE @pattern ESCAPE '\\'";
        command.Parameters.Add(CreateParameter(dbType, "@pattern", pattern));
        await connection.OpenAsync();
        await using var reader = await command.ExecuteReaderAsync();
        var leftovers = new List<string>();
        while (await reader.ReadAsync())
            leftovers.Add(reader.GetString(0));
        Assert.True(leftovers.Count == 0,
            $"Expected no '<{targetDatabase}>_restore_*' or '<{targetDatabase}>_old_*' databases but found: {string.Join(", ", leftovers)}");
    }

    private static string EscapeLike(string value) =>
        value.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");

    private static async Task AssertRestoredNewTargetAsync(DatabaseType dbType, DockerContainer container, string sourceDatabase, string targetDatabase)
    {
        await AssertTargetUsableAsync(dbType, container, targetDatabase);
        await AssertNoRestoreLeftoversAsync(dbType, container, targetDatabase);

        // A differently named SQL Server target must receive its own physical files (MOVE naming);
        // otherwise the restore would collide with the still-online source database.
        if (dbType == DatabaseType.MSSQL)
        {
            var dataDirectory = await ExecInContainerAsync(container, ["/bin/sh", "-c", "ls /var/opt/mssql/data"]);
            Assert.Contains($"{targetDatabase}.mdf", dataDirectory.Stdout);
            Assert.Contains($"{sourceDatabase}.mdf", dataDirectory.Stdout);
        }
    }

    private static async Task AssertNoTemporaryDatabasesAsync(DatabaseType dbType, DockerContainer container)
    {
        await using var connection = OpenConnection(dbType, container, "postgres");
        await using var command = connection.CreateCommand();
        // Clamped prefixes no longer start with the target name, so temporary databases are
        // matched by their suffix instead of by the target name.
        command.CommandText = """
            SELECT datname FROM pg_database
            WHERE datname LIKE @restorePattern ESCAPE '\' OR datname LIKE @oldPattern ESCAPE '\'
            """;
        command.Parameters.Add(CreateParameter(dbType, "@restorePattern", @"%\_restore\_%"));
        command.Parameters.Add(CreateParameter(dbType, "@oldPattern", @"%\_old\_%"));
        await connection.OpenAsync();
        await using var reader = await command.ExecuteReaderAsync();
        var leftovers = new List<string>();
        while (await reader.ReadAsync())
            leftovers.Add(reader.GetString(0));
        Assert.True(leftovers.Count == 0,
            $"Expected no '*_restore_*' or '*_old_*' databases but found: {string.Join(", ", leftovers)}");
    }

    // Corruption method: SQL Server backup files are truncated with shell commands inside its
    // container, PostgreSQL dumps are host files truncated with file APIs.
    private static async Task TruncateBackupAsync(DatabaseType dbType, DockerContainer container, string backupPath)
    {
        switch (dbType)
        {
            case DatabaseType.MSSQL:
            {
                var size = await GetContainerFileSizeAsync(container, backupPath);
                await ExecInContainerAsync(container, ["/bin/sh", "-c", $"truncate -s {size * 2 / 5} '{backupPath}'"]);
                break;
            }
            case DatabaseType.POSTGRE:
            {
                var size = new FileInfo(backupPath).Length;
                using var stream = new FileStream(backupPath, FileMode.Open, FileAccess.Write);
                stream.SetLength(size * 2 / 5);
                break;
            }
            default:
                throw new NotSupportedException($"Database type {dbType} is not supported.");
        }
    }

    private static async Task CleanupAsync(DatabaseType dbType, DockerContainer container, string backupPath, params string[] databases)
    {
        await DeleteBackupFileAsync(dbType, container, backupPath);

        foreach (var database in databases)
        {
            try
            {
                await using var context = CreateFacade(dbType, container, database);
                await context.Database.Drop();
            }
            catch (Exception)
            {
                // Best effort: the containers and their databases are removed at the end of the
                // run, and database creation removes leftovers from failed runs of this test.
            }
        }
    }

    private static async Task DeleteBackupFileAsync(DatabaseType dbType, DockerContainer container, string backupPath)
    {
        switch (dbType)
        {
            case DatabaseType.MSSQL:
                try
                {
                    await container.ExecAsync(["/bin/sh", "-c", $"rm -f '{backupPath}'"]);
                }
                catch (Exception)
                {
                    // Best effort: never mask the test outcome with a cleanup failure.
                }
                break;
            case DatabaseType.POSTGRE:
                try
                {
                    File.Delete(backupPath);
                }
                catch (Exception)
                {
                    // Best effort: never mask the test outcome with a cleanup failure.
                }
                break;
            default:
                throw new NotSupportedException($"Database type {dbType} is not supported.");
        }
    }

    private static async Task<ExecResult> ExecInContainerAsync(DockerContainer container, string[] command)
    {
        var result = await container.ExecAsync(command);
        Assert.True(result.ExitCode == 0,
            $"Container command '{string.Join(' ', command)}' failed with exit code {result.ExitCode}. Stdout: {result.Stdout} Stderr: {result.Stderr}");
        return result;
    }

    private static async Task<long> GetContainerFileSizeAsync(DockerContainer container, string path)
    {
        var result = await ExecInContainerAsync(container, ["/bin/sh", "-c", $"wc -c < '{path}'"]);
        return long.Parse(result.Stdout.Trim(), CultureInfo.InvariantCulture);
    }

    private static async Task AssertPgRestoreListSucceedsAsync(string backupFile)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "pg_restore",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("--list");
        startInfo.ArgumentList.Add(backupFile);

        using var process = Process.Start(startInfo);
        Assert.NotNull(process);

        // Drain both pipes concurrently; reading one while the other fills can deadlock.
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        Assert.True(process.ExitCode == 0,
            $"pg_restore --list failed with exit code {process.ExitCode}. Stdout: {await stdoutTask} Stderr: {await stderrTask}");
    }

    private static void OverwriteFileBytes(string path, long offset, int byteCount)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write);
        stream.Seek(offset, SeekOrigin.Begin);
        stream.Write(stackalloc byte[byteCount]);
    }

    private static string PseudoRandomPayload(int length, int seed)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        var state = seed * 2654435761 + 1;
        Span<char> chars = stackalloc char[length];
        for (var i = 0; i < length; i++)
        {
            // Deterministic pseudo-random text resists compression, keeping the dumped table
            // data large enough that mid-file corruption damages data instead of the TOC.
            state = (int)((1103515245L * state + 12345) & 0x7fffffff);
            chars[i] = alphabet[(int)(state % alphabet.Length)];
        }
        return new string(chars);
    }
}
