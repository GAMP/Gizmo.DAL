using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Gizmo.DAL.Extensions.DdlExtensions;

internal static class SqlServer
{
    private const int BackupDeviceOpenError = 3201;

    public static async Task<bool> LoginExists(DatabaseFacade facade, string loginName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(loginName))
            throw new ArgumentException("Login name cannot be null or empty.", nameof(loginName));

        var metadata = facade.GetConnectionMetadata();
        var cs = metadata.ChangeDatabaseTo("master").ToConnectionString();

        await using var connection = new SqlConnection(cs);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();

        command.CommandText = "SELECT COUNT(*) FROM sys.server_principals WHERE name = @loginName";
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
        var cs = metadata.ChangeDatabaseTo("master").ToConnectionString();

        await using var connection = new SqlConnection(cs);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT COUNT(*)
            FROM sys.server_role_members srm
            JOIN sys.server_principals sp ON srm.member_principal_id = sp.principal_id
            JOIN sys.server_principals sr ON srm.role_principal_id = sr.principal_id
            WHERE sp.name = @loginName AND sr.name = 'sysadmin'
        """;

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
        var cs = metadata.ChangeDatabaseTo("master").ToConnectionString();

        await using var connection = new SqlConnection(cs);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();

        command.CommandText = $"ALTER LOGIN [{loginName}] DISABLE";
        await command.ExecuteNonQueryAsync(ct);
    }

    public static async Task<bool> IsLoginDisabled(DatabaseFacade facade, string loginName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(loginName))
            throw new ArgumentException("Login name cannot be null or empty.", nameof(loginName));

        var metadata = facade.GetConnectionMetadata();
        var cs = metadata.ChangeDatabaseTo("master").ToConnectionString();

        await using var connection = new SqlConnection(cs);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();

        command.CommandText = "SELECT is_disabled FROM sys.server_principals WHERE name = @loginName";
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
        var cs = metadata.ChangeDatabaseTo("master").ToConnectionString();

        await using var connection = new SqlConnection(cs);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();

        command.CommandText = $"DROP LOGIN [{loginName}]";
        await command.ExecuteNonQueryAsync(ct);
    }

    public static async Task EnsureAdminExists(DatabaseFacade facade, string login, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(login))
                throw new ArgumentException("Login name cannot be null or empty.", nameof(login));

            var metadata = facade.GetConnectionMetadata();

            // A Windows login is created only for a Windows-authenticated connection; otherwise a SQL login.
            var useSqlAuth = OperatingSystem.IsLinux() || metadata.AuthenticationType != SQLServerAuthentication.Integrated;

            // Windows logins require a qualified NT name (DOMAIN\user or MACHINE\user),
            // otherwise SQL Server rejects the CREATE LOGIN with a cryptic error.
            if (!useSqlAuth && !login.Contains('\\'))
                throw new ArgumentException(
                    $"Login '{login}' must be a qualified Windows name (DOMAIN\\user or MACHINE\\user).",
                    nameof(login));

            var cs = metadata.ChangeDatabaseTo("master").ToConnectionString();

            await using var connection = new SqlConnection(cs);
            await connection.OpenAsync(ct);

            await using var command = connection.CreateCommand();

            command.CommandText = """
                SELECT sp.name, sp.is_disabled, sp.type
                FROM sys.server_principals AS sp
                WHERE sp.name = @loginName
            """;

            command.Parameters.AddWithValue("@loginName", login);

            string existingLogin = null;
            bool loginDisabled = false;
            string loginType = null;

            await using (var reader = await command.ExecuteReaderAsync(ct))
            {
                if (await reader.ReadAsync(ct))
                {
                    existingLogin = reader.GetString(0);
                    loginDisabled = reader.GetBoolean(1);
                    loginType = reader.GetString(2);
                }
            }

            // Type codes: 'S' = SQL login, 'U' = Windows user, 'G' = Windows group.
            var existingMatchesIntent = useSqlAuth
                ? loginType == "S"
                : loginType is "U" or "G";

            if (!string.IsNullOrEmpty(existingLogin) && existingMatchesIntent)
            {
                if (loginDisabled)
                {
                    command.Parameters.Clear();
                    command.CommandText = $"ALTER LOGIN [{existingLogin}] ENABLE";
                    await command.ExecuteNonQueryAsync(ct);
                }
                return;
            }

            command.Parameters.Clear();

            string createLoginCommand;
            if (useSqlAuth)
            {
                // CREATE LOGIN cannot parameterize the password, so escape embedded quotes.
                // The new SQL login reuses the admin connection's password.
                var escapedPassword = (metadata.Password ?? string.Empty).Replace("'", "''");
                createLoginCommand = $"""
                    CREATE LOGIN [{login}] WITH PASSWORD = N'{escapedPassword}', DEFAULT_DATABASE = [master], CHECK_POLICY = OFF;
                    ALTER SERVER ROLE [sysadmin] ADD MEMBER [{login}];
                """;
            }
            else
            {
                createLoginCommand = $"""
                    CREATE LOGIN [{login}] FROM WINDOWS;
                    ALTER SERVER ROLE [sysadmin] ADD MEMBER [{login}];
                """;
            }

            if (!string.IsNullOrEmpty(existingLogin))
            {
                // Existing principal's auth type doesn't match intent — drop and recreate.
                command.CommandText = $"DROP LOGIN [{existingLogin}]";
                await command.ExecuteNonQueryAsync(ct);
            }

            command.CommandText = createLoginCommand;
            await command.ExecuteNonQueryAsync(ct);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to create SQL Server login '{login}'.", ex);
        }
    }

    public static async Task<IEnumerable<string>> GetNonSystemDbNames(DatabaseFacade facade, CancellationToken ct)
    {
        try
        {
            var metadata = facade.GetConnectionMetadata();
            var cs = metadata.ChangeDatabaseTo("master").ToConnectionString();

            await using var connection = new SqlConnection(cs);
            await connection.OpenAsync(ct);

            await using var command = connection.CreateCommand();

            command.CommandText = """
                SELECT name
                FROM master.sys.databases
                WHERE name NOT IN ('master', 'tempdb', 'model', 'msdb')
                ORDER BY name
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
            throw new InvalidOperationException("Failed to retrieve SQL Server database names.", ex);
        }
    }

    public static async Task<bool> Exists(DatabaseFacade facade, CancellationToken ct)
    {
        try
        {
            var metadata = facade.GetConnectionMetadata();
            var cs = metadata.ChangeDatabaseTo("master").ToConnectionString();

            await using var connection = new SqlConnection(cs);
            await connection.OpenAsync(ct);

            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sys.databases WHERE [name] = @databaseName";
            command.Parameters.AddWithValue("@databaseName", metadata.DatabaseName);

            await using var reader = await command.ExecuteReaderAsync(ct);

            var found = false;

            if (await reader.ReadAsync(ct))
            {
                found = Convert.ToInt32(reader[0]) > 0;
            }

            return found;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Failed to check if SQL Server database exists.", ex);
        }
    }

    public static async Task Backup(DatabaseFacade facade, string backupFile, CancellationToken ct)
    {
        try
        {
            var metadata = facade.GetConnectionMetadata();
            var cs = metadata.ChangeDatabaseTo("master").ToConnectionString();

            await using var connection = new SqlConnection(cs);
            await connection.OpenAsync(ct);

            await using var command = connection.CreateCommand();

            command.CommandText = $"""
                BACKUP DATABASE [{metadata.DatabaseName}]
                TO DISK = @backupFile
                WITH FORMAT, INIT, SKIP, NOREWIND, NOUNLOAD, STATS = 10
            """;

            command.Parameters.AddWithValue("@backupFile", backupFile);
            command.CommandTimeout = 1000;
            await command.ExecuteNonQueryAsync(ct);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to backup SQL Server database to '{backupFile}'.", ex);
        }
    }

    public static async Task Restore(DatabaseFacade facade, string backupFile, CancellationToken ct)
    {
        string stagedFile = null;

        try
        {
            var metadata = facade.GetConnectionMetadata();

            if (IsSystemDb(metadata.DatabaseName))
                throw new InvalidOperationException($"Cannot restore system database '{metadata.DatabaseName}'.");

            stagedFile = await StageBackupIfUnreadable(metadata, backupFile, ct);

            await RestoreDb(facade, metadata, stagedFile ?? backupFile, ct);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to restore SQL Server database from '{backupFile}'.", ex);
        }
        finally
        {
            if (stagedFile is not null)
            {
                try
                {
                    File.Delete(stagedFile);
                }
                catch (Exception ex)
                {
                    Trace.TraceWarning($"Failed to remove staged backup '{stagedFile}': {ex.Message}");
                }
            }
        }
    }

    /// <summary>
    /// SQL Server reads RESTORE files with its service account, which often cannot read the caller's files (for example the user Temp folder).
    /// For a server on this machine that cannot open the file, copies it to the server backup folder, which the service can always read.
    /// Returns the copy path, or null when no copy is needed or possible (remote server, container, unknown folder).
    /// </summary>
    private static async Task<string> StageBackupIfUnreadable(IConnectionMetadata metadata, string backupFile, CancellationToken ct)
    {
        if (!IsLocalHost(metadata.Host) || !File.Exists(backupFile))
            return null;

        await using var connection = new SqlConnection(metadata.ChangeDatabaseTo("master").ToConnectionString());
        await connection.OpenAsync(ct);

        try
        {
            await using var probe = connection.CreateCommand();
            probe.CommandText = "RESTORE FILELISTONLY FROM DISK = @backupFile";
            probe.Parameters.AddWithValue("@backupFile", backupFile);
            probe.CommandTimeout = 0;
            await using var reader = await probe.ExecuteReaderAsync(ct);
            return null;
        }
        catch (SqlException ex) when (ex.Errors.Cast<SqlError>().Any(e => e.Number == BackupDeviceOpenError))
        {
            // The server cannot open the file; try a copy below.
        }

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(512))";
        var backupFolder = await command.ExecuteScalarAsync(ct) as string;

        // A server in a container reports a folder that does not exist on this machine; validation then fails without changes.
        if (string.IsNullOrEmpty(backupFolder) || !Directory.Exists(backupFolder))
            return null;

        var stagedFile = Path.Combine(backupFolder, $"GizmoRestore_{Guid.NewGuid():N}.bak");

        try
        {
            File.Copy(backupFile, stagedFile, false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            throw new InvalidOperationException(
                $"SQL Server cannot read '{backupFile}' and the file cannot be copied to the server backup folder '{backupFolder}'. Run the application as administrator. No database was changed.", ex);
        }

        return stagedFile;
    }

    private static bool IsSystemDb(string name) =>
        name.Equals("master", StringComparison.OrdinalIgnoreCase)
        || name.Equals("tempdb", StringComparison.OrdinalIgnoreCase)
        || name.Equals("model", StringComparison.OrdinalIgnoreCase)
        || name.Equals("msdb", StringComparison.OrdinalIgnoreCase);

    private static bool IsLocalHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;

        var name = host.Trim();

        // Strip a protocol prefix such as "tcp:" and the instance name or port.
        var separator = name.IndexOf(':');
        if (separator >= 0 && name.IndexOf(':', separator + 1) < 0)
            name = name[(separator + 1)..];

        name = name.Split('\\', ',')[0].Trim();

        return name is "." or "127.0.0.1" or "::1"
            || name.Equals("(local)", StringComparison.OrdinalIgnoreCase)
            || name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || name.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task RestoreDb(DatabaseFacade facade, IConnectionMetadata metadata, string backupFile, CancellationToken ct)
    {
        await ValidateBackup(facade, backupFile, ct);

        var backupFiles = await GetBackupFiles(metadata, backupFile, ct);

        var masterConnectionString = metadata.ChangeDatabaseTo("master").ToConnectionString();
        await using var masterConnection = new SqlConnection(masterConnectionString);
        await masterConnection.OpenAsync(ct);

        var directories = await GetDefaultDirectories(masterConnection, ct);
        var moveStatement = new StringBuilder();
        var dataIndex = 0;
        var logIndex = 0;
        foreach (var file in backupFiles)
        {
            var target = file.Type switch
            {
                "D" => JoinServerPath(directories.dataDirectory, dataIndex++ == 0 ? $"{metadata.DatabaseName}.mdf" : $"{metadata.DatabaseName}_{dataIndex - 1}.ndf"),
                "L" => JoinServerPath(directories.logDirectory, logIndex++ == 0 ? $"{metadata.DatabaseName}_log.ldf" : $"{metadata.DatabaseName}_log_{logIndex - 1}.ldf"),
                _ => throw new NotSupportedException($"Unsupported SQL Server backup file type '{file.Type}'.")
            };

            moveStatement.Append($"MOVE N'{file.LogicalName.Replace("'", "''")}' TO N'{target.Replace("'", "''")}',");
        }

        var dbIdentifier = metadata.DatabaseName.Replace("]", "]]");
        var exists = await Exists(facade, ct);

        if (exists)
            await masterConnection.ExecuteCommand($"ALTER DATABASE [{dbIdentifier}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE", ct);

        try
        {
            await masterConnection.ExecuteCommand($"""
                RESTORE DATABASE [{dbIdentifier}] FROM DISK = @backupFile
                WITH FILE = 1, {moveStatement} NOUNLOAD, STATS = 10, REPLACE, RECOVERY
                """, ct, backupFile);

            if (exists)
                await masterConnection.ExecuteCommand($"ALTER DATABASE [{dbIdentifier}] SET MULTI_USER", CancellationToken.None);
        }
        catch (Exception restoreError)
        {
            if (exists)
            {
                try
                {
                    await masterConnection.ExecuteCommand($"ALTER DATABASE [{dbIdentifier}] SET MULTI_USER", CancellationToken.None);
                }
                catch (Exception cleanupError)
                {
                    throw new AggregateException("SQL Server restore failed and MULTI_USER cleanup also failed.", restoreError, cleanupError);
                }
            }

            throw;
        }
    }

    private static async Task ValidateBackup(DatabaseFacade facade, string backupFile, CancellationToken ct)
    {
        try
        {
            var metadata = facade.GetConnectionMetadata();
            var cs = metadata.ChangeDatabaseTo("master").ToConnectionString();

            await using var connection = new SqlConnection(cs);
            await connection.OpenAsync(ct);

            await using (var verify = connection.CreateCommand())
            {
                verify.CommandText = "RESTORE VERIFYONLY FROM DISK = @backupFile";
                verify.Parameters.AddWithValue("@backupFile", backupFile);
                verify.CommandTimeout = 0;
                await verify.ExecuteNonQueryAsync(ct);
            }

            var files = await GetBackupFiles(metadata, backupFile, ct);

            if (!files.Any(file => file.Type == "D"))
                throw new InvalidOperationException("Backup contains no data files.");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"The database server/tool cannot read '{backupFile}' or it is not a valid backup.", ex);
        }
    }

    private static async Task<List<BackupFile>> GetBackupFiles(IConnectionMetadata metadata, string backupFile, CancellationToken ct)
    {
        var cs = metadata.ChangeDatabaseTo("master").ToConnectionString();
        await using var connection = new SqlConnection(cs);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "RESTORE FILELISTONLY FROM DISK = @backupFile";
        command.Parameters.AddWithValue("@backupFile", backupFile);
        command.CommandTimeout = 0;
        await using var reader = await command.ExecuteReaderAsync(ct);
        var files = new List<BackupFile>();
        while (await reader.ReadAsync(ct))
        {
            var logicalName = reader["LogicalName"]?.ToString();
            var type = reader["Type"]?.ToString();
            if (string.IsNullOrEmpty(logicalName))
                continue;
            if (type is not ("D" or "L"))
                throw new NotSupportedException($"Unsupported file type: {type}");
            files.Add(new BackupFile { LogicalName = logicalName, Type = type });
        }
        return files;
    }

    private static string JoinServerPath(string directory, string name) =>
        directory.TrimEnd('/', '\\') + (directory.Contains('\\') ? "\\" : "/") + name;

    private static async Task ExecuteCommand(this SqlConnection connection, string sql, CancellationToken ct, string backupFile = null)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;

        if (backupFile != null)
            command.Parameters.AddWithValue("@backupFile", backupFile);

        command.CommandTimeout = 0;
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

            var cs = metadata.ChangeDatabaseTo("master").ToConnectionString();

            await using var connection = new SqlConnection(cs);
            await connection.OpenAsync(ct);

            await using var command = connection.CreateCommand();

            // Force disconnect all users by setting the database to single user mode before dropping it
            command.CommandText = $"ALTER DATABASE [{metadata.DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE";
            await command.ExecuteNonQueryAsync(ct);

            command.CommandText = $"DROP DATABASE [{metadata.DatabaseName}]";
            await command.ExecuteNonQueryAsync(ct);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Failed to drop SQL Server database.", ex);
        }
    }

    public static async Task Create(DatabaseFacade facade, CancellationToken ct)
    {
        var metadata = facade.GetConnectionMetadata();

        try
        {
            var masterConnectionString = metadata.ChangeDatabaseTo("master").ToConnectionString();

            await using var connection = new SqlConnection(masterConnectionString);
            await connection.OpenAsync(ct);

            await using var command = connection.CreateCommand();

            // Create the database with proper file locations
            command.CommandText = $"""
                CREATE DATABASE [{metadata.DatabaseName}];
            """;
            await command.ExecuteNonQueryAsync(ct);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to create SQL Server database '{metadata.DatabaseName}'.", ex);
        }
    }

    private static async Task<(string dataDirectory, string logDirectory)> GetDefaultDirectories(SqlConnection connection, CancellationToken ct)
    {
        string dataDirectory = null;
        string logDirectory = null;

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT
                    CONVERT(nvarchar(4000), SERVERPROPERTY('InstanceDefaultDataPath')) AS DefaultData,
                    CONVERT(nvarchar(4000), SERVERPROPERTY('InstanceDefaultLogPath')) AS DefaultLog
                """;

            await using var reader = await command.ExecuteReaderAsync(ct);

            while (await reader.ReadAsync(ct))
            {
                dataDirectory = reader["DefaultData"].ToString();
                logDirectory = reader["DefaultLog"].ToString();
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Failed to get SQL Server default directories.", ex);
        }

        if (string.IsNullOrEmpty(dataDirectory) || string.IsNullOrEmpty(logDirectory))
        {
            throw new InvalidOperationException("Could not determine SQL Server default data and log directories.");
        }

        return (dataDirectory, logDirectory);
    }

    private record BackupFile
    {
        public string LogicalName { get; init; }
        public string Type { get; init; }
    }
}
