using System;
using System.Threading.Tasks;
using DotNet.Testcontainers.Containers;
using Gizmo.DAL;
using Gizmo.DAL.Extensions;
using Gizmo.DAL.Tests.Extensions.Database.DdlExtensions;
using Xunit;

namespace Gizmo.DAL.Tests.Extensions.Database;

/// <summary>
/// Container tests for backup validation and safe restore (<see cref="DdlOperations"/>) on SQL Server and PostgreSQL.
/// </summary>
/// <remarks>
/// SQL Server backup files live inside its container: they are produced through the production
/// backup path and, when corruption is required, damaged in place with shell commands inside the
/// container. PostgreSQL client tools run on the host, so its backup files are host files under
/// %TEMP% and corruption is applied with host file APIs. Every database a test creates is dropped
/// again, and database creation removes leftovers from failed earlier runs, so reruns stay deterministic.
/// </remarks>
[Collection("DatabaseCollection")]
public class BackupRestoreTests(DatabaseTestFixture fixture)
{
    private readonly DatabaseTestFixture _fixture = fixture;

    [Theory]
    [InlineData(DatabaseType.MSSQL)]
    [InlineData(DatabaseType.POSTGRE)]
    public async Task Restore_NewTargetName_RestoresRowsAndPreservesSource(DatabaseType dbType) =>
        await BackupRestoreTestsImpl.Restore_NewTargetName_RestoresRowsAndPreservesSource(dbType, GetContainer(dbType));

    [Theory]
    [InlineData(DatabaseType.MSSQL)]
    [InlineData(DatabaseType.POSTGRE)]
    public async Task Restore_ExistingTarget_ReplacesData(DatabaseType dbType) =>
        await BackupRestoreTestsImpl.Restore_ExistingTarget_ReplacesData(dbType, GetContainer(dbType));

    [Theory]
    [InlineData(DatabaseType.MSSQL)]
    [InlineData(DatabaseType.POSTGRE)]
    public async Task Restore_TruncatedBackup_ThrowsAndPreservesTarget(DatabaseType dbType) =>
        await BackupRestoreTestsImpl.Restore_TruncatedBackup_ThrowsAndPreservesTarget(dbType, GetContainer(dbType));

    [Theory]
    [InlineData(DatabaseType.MSSQL)]
    [InlineData(DatabaseType.POSTGRE)]
    public async Task Restore_MissingBackupFile_ThrowsAndPreservesTarget(DatabaseType dbType) =>
        await BackupRestoreTestsImpl.Restore_MissingBackupFile_ThrowsAndPreservesTarget(dbType, GetContainer(dbType));

    [Theory]
    [InlineData(DatabaseType.MSSQL)]
    [InlineData(DatabaseType.POSTGRE)]
    public async Task Restore_SystemDatabaseNameMixedCase_RejectedBeforeChanges(DatabaseType dbType) =>
        await BackupRestoreTestsImpl.Restore_SystemDatabaseNameMixedCase_RejectedBeforeChanges(dbType, GetContainer(dbType));

    [Theory]
    [InlineData(DatabaseType.POSTGRE)]
    public async Task Restore_ExistingTarget_MaxLengthName_ReplacesWithoutLeftovers(DatabaseType dbType) =>
        await BackupRestoreTestsImpl.Restore_ExistingTarget_MaxLengthName_ReplacesWithoutLeftovers(dbType, GetContainer(dbType));

    [Theory]
    [InlineData(DatabaseType.POSTGRE)]
    public async Task Restore_ImportFailingBackup_PreservesTargetWithoutLeftovers(DatabaseType dbType) =>
        await BackupRestoreTestsImpl.Restore_ImportFailingBackup_PreservesTargetWithoutLeftovers(dbType, GetContainer(dbType));

    private DockerContainer GetContainer(DatabaseType dbType) => dbType switch
    {
        DatabaseType.MSSQL => _fixture.SqlServerContainer,
        DatabaseType.POSTGRE => _fixture.PostgreSqlContainer,
        _ => throw new NotSupportedException($"Database type {dbType} is not supported."),
    };
}
