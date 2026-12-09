using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace Gizmo.DAL.Extensions.DdlExtensions;

internal static class PostgreSql
{
    public static async Task<bool> LoginExists(DatabaseFacade facade, string loginName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(loginName))
            throw new ArgumentException("Login name cannot be null or empty.", nameof(loginName));

        var metadata = facade.GetConnectionMetadata();
        var cs = metadata.ToConnectionString();

        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();

        command.CommandText = "SELECT COUNT(*) FROM pg_roles WHERE rolname = @loginName";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@loginName";
        parameter.Value = loginName;
        command.Parameters.Add(parameter);

        var result = await command.ExecuteScalarAsync(ct);
        return Convert.ToInt32(result) > 0;
    }

    public static async Task<bool> HasAdminPermissions(DatabaseFacade facade, string loginName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(loginName))
            throw new ArgumentException("Login name cannot be null or empty.", nameof(loginName));

        var metadata = facade.GetConnectionMetadata();
        var cs = metadata.ToConnectionString();

        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();

        command.CommandText = "SELECT COUNT(*) FROM pg_roles WHERE rolname = @loginName AND rolsuper = true";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@loginName";
        parameter.Value = loginName;
        command.Parameters.Add(parameter);

        var result = await command.ExecuteScalarAsync(ct);
        return Convert.ToInt32(result) > 0;
    }

    public static async Task DisableLogin(DatabaseFacade facade, string loginName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(loginName))
            throw new ArgumentException("Login name cannot be null or empty.", nameof(loginName));

        var metadata = facade.GetConnectionMetadata();
        var cs = metadata.ToConnectionString();

        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();

        command.CommandText = $"ALTER ROLE \"{loginName}\" NOLOGIN";
        await command.ExecuteNonQueryAsync(ct);
    }

    public static async Task<bool> IsLoginDisabled(DatabaseFacade facade, string loginName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(loginName))
            throw new ArgumentException("Login name cannot be null or empty.", nameof(loginName));

        var metadata = facade.GetConnectionMetadata();
        var cs = metadata.ToConnectionString();

        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();

        command.CommandText = "SELECT NOT rolcanlogin FROM pg_roles WHERE rolname = @loginName";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@loginName";
        parameter.Value = loginName;
        command.Parameters.Add(parameter);

        var result = await command.ExecuteScalarAsync(ct);
        return result != null && Convert.ToBoolean(result);
    }

    public static async Task DropLogin(DatabaseFacade facade, string loginName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(loginName))
            throw new ArgumentException("Login name cannot be null or empty.", nameof(loginName));

        var metadata = facade.GetConnectionMetadata();
        var cs = metadata.ToConnectionString();

        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();

        command.CommandText = $"DROP ROLE IF EXISTS \"{loginName}\"";
        await command.ExecuteNonQueryAsync(ct);
    }

    public static async Task EnsureAdminExists(DatabaseFacade facade, string login, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(login))
                throw new ArgumentException("Login name cannot be null or empty.", nameof(login));

            var metadata = facade.GetConnectionMetadata();
            var cs = metadata.ChangeDatabaseTo("postgres").ToConnectionString();

            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);

            await using var command = connection.CreateCommand();

            // Check if role exists with detailed info
            command.CommandText = """
                SELECT r.rolname,
                    NOT r.rolcanlogin as is_disabled,
                    CASE WHEN r.rolpassword IS NOT NULL THEN 'P' ELSE 'N' END as has_password
                FROM pg_roles r
                WHERE r.rolname = @loginName
            """;

            command.Parameters.AddWithValue("@loginName", login);

            string existingLogin = null;
            bool loginDisabled = false;
            string hasPassword = null;

            await using (var reader = await command.ExecuteReaderAsync(ct))
            {
                if (await reader.ReadAsync(ct))
                {
                    existingLogin = reader.GetString(0);
                    loginDisabled = reader.GetBoolean(1);
                    hasPassword = reader.GetString(2);
                }
            }

            // If role exists and has password, no need to recreate
            if (!string.IsNullOrEmpty(existingLogin) && hasPassword == "P")
            {
                // Just ensure the role is enabled if it was disabled
                if (loginDisabled)
                {
                    command.Parameters.Clear();
                    command.CommandText = $"ALTER ROLE \"{existingLogin}\" LOGIN";
                    await command.ExecuteNonQueryAsync(ct);
                }
                return; // Role already exists with password
            }

            command.Parameters.Clear();

            if (string.IsNullOrEmpty(existingLogin))
            {
                command.CommandText = $"CREATE ROLE \"{login}\" LOGIN SUPERUSER PASSWORD '{metadata.Password}'";
                await command.ExecuteNonQueryAsync(ct);
            }
            else
            {
                command.CommandText = $"ALTER ROLE \"{existingLogin}\" LOGIN SUPERUSER PASSWORD '{metadata.Password}'";
                await command.ExecuteNonQueryAsync(ct);
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to create PostgreSQL login '{login}'.", ex);
        }
    }

    public static async Task<IEnumerable<string>> GetNonSystemDbNames(DatabaseFacade facade, CancellationToken ct)
    {
        try
        {
            var metadata = facade.GetConnectionMetadata();
            var cs = metadata.ChangeDatabaseTo("postgres").ToConnectionString();

            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);

            await using var command = connection.CreateCommand();

            command.CommandText = """
                SELECT datname
                FROM pg_database
                WHERE datistemplate = false
                AND datname NOT IN ('postgres')
                ORDER BY datname
            """;

            var dbNames = new List<string>();

            await using (var reader = await command.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    dbNames.Add(reader.GetString(0));
                }
            }

            return dbNames;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Failed to retrieve PostgreSQL database names.", ex);
        }
    }

    public static async Task<bool> Exists(DatabaseFacade facade, CancellationToken ct)
    {
        try
        {
            var metadata = facade.GetConnectionMetadata();
            var cs = metadata.ChangeDatabaseTo("postgres").ToConnectionString();

            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);

            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM pg_database WHERE datname = @databaseName";
            command.Parameters.AddWithValue("@databaseName", metadata.DatabaseName);

            var found = false;

            await using (var reader = await command.ExecuteReaderAsync(ct))
            {
                if (await reader.ReadAsync(ct))
                {
                    found = Convert.ToInt32(reader[0]) > 0;
                }
            }

            return found;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Failed to check if PostgreSQL database exists.", ex);
        }
    }

    public static async Task Backup(DatabaseFacade facade, string backupFile, CancellationToken ct)
    {
        try
        {
            var metadata = facade.GetConnectionMetadata();

            var (exitCode, stderr) = await RunPgTool("pg_dump", metadata, ["-d", metadata.DatabaseName, "-f", backupFile, "-Fc", "--no-owner", "--no-privileges"], ct);

            // Check for actual errors, not just warnings
            if (exitCode != 0)
            {
                throw new InvalidOperationException($"pg_dump failed with error code {exitCode}: {stderr}");
            }
            else if (!string.IsNullOrEmpty(stderr) && !stderr.Contains("warning:"))
            {
                // Only throw on non-warning messages
                throw new InvalidOperationException($"pg_dump generated error: {stderr}");
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to backup PostgreSQL database to '{backupFile}'", ex);
        }
    }

    public static async Task Restore(DatabaseFacade facade, string backupFile, CancellationToken ct)
    {
        try
        {
            var metadata = facade.GetConnectionMetadata();

            if (IsSystemDb(metadata.DatabaseName))
                throw new InvalidOperationException($"Cannot restore system database '{metadata.DatabaseName}'.");

            await ValidateBackup(backupFile, ct);

            await RestoreDb(metadata, backupFile, ct);
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Restore completed, but leftover old database", StringComparison.Ordinal))
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to restore PostgreSQL database from '{backupFile}'", ex);
        }
    }

    /// <summary>
    /// Restores into a scratch database, then swaps it with the target by rename.
    /// The target stays unchanged until the restore into the scratch database succeeds; on failure the original name is restored and the scratch database is dropped.
    /// </summary>
    private static async Task RestoreDb(IConnectionMetadata metadata, string backupFile, CancellationToken ct)
    {
        var scratchName = CreateTempDbName(metadata.DatabaseName, "_restore_");

        var adminConnectionString = metadata.ChangeDatabaseTo("postgres").ToConnectionString();

        var targetExists = await adminConnectionString.DatabaseExists(metadata.DatabaseName, ct);
        var scratchCreated = false;
        var originalRenamed = false;

        var oldName = CreateTempDbName(metadata.DatabaseName, "_old_");

        try
        {
            await adminConnectionString.ExecuteCommand($"CREATE DATABASE {QuoteIdentifier(scratchName)}", ct);

            scratchCreated = true;

            var (exitCode, stderr) = await RunPgTool("pg_restore", metadata,
                [
                    "-d",
                    scratchName,
                    "--exit-on-error",
                    "--no-owner",
                    "--no-acl",
                    "--no-comments",
                    "--disable-triggers",
                    "-v",
                    backupFile
                ], ct);

            if (exitCode != 0)
                throw new InvalidOperationException($"pg_restore failed with error code {exitCode}: {stderr}");

            await adminConnectionString.TerminateConnections(metadata.DatabaseName, ct);

            if (targetExists)
            {
                await adminConnectionString.ExecuteCommand($"ALTER DATABASE {QuoteIdentifier(metadata.DatabaseName)} RENAME TO {QuoteIdentifier(oldName)}", ct);
                originalRenamed = true;
            }
            try
            {
                await adminConnectionString.ExecuteCommand($"ALTER DATABASE {QuoteIdentifier(scratchName)} RENAME TO {QuoteIdentifier(metadata.DatabaseName)}", ct);
                scratchCreated = false;
            }
            catch
            {
                if (originalRenamed)
                {
                    await adminConnectionString.ExecuteCommand($"ALTER DATABASE {QuoteIdentifier(oldName)} RENAME TO {QuoteIdentifier(metadata.DatabaseName)}", CancellationToken.None);
                    originalRenamed = false;
                }
                throw;
            }
            if (originalRenamed)
            {
                await adminConnectionString.TerminateConnections(oldName, CancellationToken.None);

                try
                {
                    await adminConnectionString.ExecuteCommand($"DROP DATABASE {QuoteIdentifier(oldName)}", CancellationToken.None);
                }
                catch (Exception cleanupError)
                {
                    throw new InvalidOperationException($"Restore completed, but leftover old database '{oldName}' could not be dropped.", cleanupError);
                }
            }
        }
        catch
        {
            if (scratchCreated)
                await adminConnectionString.ExecuteCommand($"DROP DATABASE IF EXISTS {QuoteIdentifier(scratchName)}", CancellationToken.None);

            throw;
        }
    }

    private static async Task ValidateBackup(string backupFile, CancellationToken ct)
    {
        try
        {
            // Reads only the archive table of contents; no server connection is needed.
            var (exitCode, stderr) = await RunPgTool("pg_restore", null, ["--list", backupFile], ct);

            if (exitCode != 0)
                throw new InvalidOperationException(stderr);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"The database server/tool cannot read '{backupFile}' or it is not a valid backup.", ex);
        }
    }

    /// <summary>
    /// Runs a PostgreSQL client tool (pg_dump, pg_restore) from PATH. With <paramref name="metadata"/>, connects to the
    /// configured host, port and user; the password is passed only through the child PGPASSWORD variable.
    /// </summary>
    private static async Task<(int ExitCode, string Stderr)> RunPgTool(string tool, IConnectionMetadata metadata, IEnumerable<string> arguments, CancellationToken ct)
    {
        var allArguments = new List<string>();

        if (metadata is not null)
            allArguments.AddRange(["-h", metadata.Host, "-p", (metadata.Port ?? 5432).ToString(), "-U", metadata.Username]);

        allArguments.AddRange(arguments);

        using var process = CreateProcess(tool, allArguments, metadata?.Password);

        var (_, stderr) = await RunProcess(process, ct);

        return (process.ExitCode, stderr);
    }

    private static Process CreateProcess(string fileName, IEnumerable<string> arguments, string password)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (!string.IsNullOrEmpty(password))
            startInfo.Environment["PGPASSWORD"] = password;

        return new Process { StartInfo = startInfo };
    }

    private static async Task<(string Stdout, string Stderr)> RunProcess(Process process, CancellationToken ct)
    {
        process.Start();

        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);

        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        return (await stdoutTask, await stderrTask);
    }

    private static string QuoteIdentifier(string value) => $"\"{value.Replace("\"", "\"\"")}\"";

    private static string CreateTempDbName(string databaseName, string suffix)
    {
        suffix += Guid.NewGuid().ToString("N")[..8];
        var maxNameBytes = 63 - Encoding.UTF8.GetByteCount(suffix);
        var prefixLength = 0;
        var prefixBytes = 0;
        foreach (var rune in databaseName.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;

            if (prefixBytes + runeBytes > maxNameBytes)
                break;

            prefixBytes += runeBytes;
            prefixLength += rune.Utf16SequenceLength;
        }
        return databaseName[..prefixLength] + suffix;
    }

    private static bool IsSystemDb(string name) =>
        name.Equals("postgres", StringComparison.OrdinalIgnoreCase)
        || name.Equals("template0", StringComparison.OrdinalIgnoreCase)
        || name.Equals("template1", StringComparison.OrdinalIgnoreCase);

    private static async Task<bool> DatabaseExists(this string connectionString, string name, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = @name)";
        command.Parameters.AddWithValue("@name", name);
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }

    private static async Task TerminateConnections(this string connectionString, string databaseName, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @databaseName AND pid <> pg_backend_pid()";
        command.Parameters.AddWithValue("@databaseName", databaseName);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task ExecuteCommand(this string connectionString, string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }

    public static async Task Drop(DatabaseFacade facade, CancellationToken ct)
    {
        try
        {
            var metadata = facade.GetConnectionMetadata();

            if (IsSystemDb(metadata.DatabaseName))
            {
                throw new InvalidOperationException($"Cannot drop system database '{metadata.DatabaseName}'.");
            }

            var cs = metadata.ChangeDatabaseTo("postgres").ToConnectionString();

            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);

            // Disconnect all users
            await using var command = connection.CreateCommand();

            command.CommandText = """
                SELECT pg_terminate_backend(pg_stat_activity.pid)
                FROM pg_stat_activity
                WHERE pg_stat_activity.datname = @databaseName
                AND pid <> pg_backend_pid()
            """;

            command.Parameters.AddWithValue("@databaseName", metadata.DatabaseName);
            await command.ExecuteNonQueryAsync(ct);

            command.Parameters.Clear();
            command.CommandText = $"DROP DATABASE IF EXISTS \"{metadata.DatabaseName}\"";
            await command.ExecuteNonQueryAsync(ct);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Failed to drop PostgreSQL database.", ex);
        }
    }

    public static async Task Create(DatabaseFacade facade, CancellationToken ct)
    {
        try
        {
            var metadata = facade.GetConnectionMetadata();
            var cs = metadata.ChangeDatabaseTo("postgres").ToConnectionString();

            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);

            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE DATABASE \"{metadata.DatabaseName}\"";
            await command.ExecuteNonQueryAsync(ct);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to create PostgreSQL database '{facade.GetConnectionMetadata().DatabaseName}'.", ex);
        }
    }
}
