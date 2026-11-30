using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Clarity.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261130205024_ApplicationUsage : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ApplicationUsageSnapshots",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                WorkspaceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ProjectId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                EnvironmentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ContextJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                DiagnosticsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                InterpretationHash = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                ContentHash = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                BlobName = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                ContentBytes = table.Column<long>(type: "bigint", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                ConfirmedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                PurgedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                ActorTenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ActorObjectId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                CorrelationId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ApplicationUsageSnapshots", x => new { x.WorkspaceId, x.Id });
                table.ForeignKey(
                    name: "FK_ApplicationUsageSnapshots_ClientWorkspaces_WorkspaceId",
                    column: x => x.WorkspaceId,
                    principalTable: "ClientWorkspaces",
                    principalColumn: "Id");
                table.ForeignKey(
                    name: "FK_ApplicationUsageSnapshots_Environments_WorkspaceId_ProjectId_EnvironmentId",
                    columns: x => new { x.WorkspaceId, x.ProjectId, x.EnvironmentId },
                    principalTable: "Environments",
                    principalColumns: new[] { "WorkspaceId", "ProjectId", "Id" });
            });

        migrationBuilder.CreateTable(
            name: "ApplicationUsageRows",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                WorkspaceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                SnapshotId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Line = table.Column<int>(type: "int", nullable: false),
                AppId = table.Column<string>(type: "varchar(36)", unicode: false, maxLength: 36, nullable: true),
                AppDisplayName = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                MixedEvents = table.Column<long>(type: "bigint", nullable: true),
                SuccessfulEvents = table.Column<long>(type: "bigint", nullable: true),
                FailedEvents = table.Column<long>(type: "bigint", nullable: true),
                UnknownOutcomeEvents = table.Column<long>(type: "bigint", nullable: true),
                IdentifiableUsers = table.Column<long>(type: "bigint", nullable: true),
                UnidentifiedEvents = table.Column<long>(type: "bigint", nullable: true),
                FirstSeenUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                LastSeenUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                SampleCoverage = table.Column<int>(type: "int", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ApplicationUsageRows", x => new { x.WorkspaceId, x.Id });
                table.ForeignKey(
                    name: "FK_ApplicationUsageRows_ApplicationUsageSnapshots_WorkspaceId_SnapshotId",
                    columns: x => new { x.WorkspaceId, x.SnapshotId },
                    principalTable: "ApplicationUsageSnapshots",
                    principalColumns: new[] { "WorkspaceId", "Id" });
                table.ForeignKey(
                    name: "FK_ApplicationUsageRows_ClientWorkspaces_WorkspaceId",
                    column: x => x.WorkspaceId,
                    principalTable: "ClientWorkspaces",
                    principalColumn: "Id");
            });

        migrationBuilder.CreateIndex(
            name: "IX_ApplicationUsageRows_WorkspaceId_SnapshotId_AppId",
            table: "ApplicationUsageRows",
            columns: new[] { "WorkspaceId", "SnapshotId", "AppId" });

        migrationBuilder.CreateIndex(
            name: "IX_ApplicationUsageRows_WorkspaceId_SnapshotId_Line",
            table: "ApplicationUsageRows",
            columns: new[] { "WorkspaceId", "SnapshotId", "Line" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ApplicationUsageSnapshots_WorkspaceId_ProjectId_EnvironmentId_CreatedAtUtc",
            table: "ApplicationUsageSnapshots",
            columns: new[] { "WorkspaceId", "ProjectId", "EnvironmentId", "CreatedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_ApplicationUsageSnapshots_WorkspaceId_ProjectId_EnvironmentId_InterpretationHash",
            table: "ApplicationUsageSnapshots",
            columns: new[] { "WorkspaceId", "ProjectId", "EnvironmentId", "InterpretationHash" },
            unique: true,
            filter: "[PurgedAtUtc] IS NULL");

        migrationBuilder.Sql("""
            CREATE SECURITY POLICY Security.ApplicationUsageSnapshotsBoundary
            ADD FILTER PREDICATE Security.WorkspaceAccess(WorkspaceId) ON dbo.ApplicationUsageSnapshots,
            ADD BLOCK PREDICATE Security.WorkspaceAccess(WorkspaceId) ON dbo.ApplicationUsageSnapshots AFTER INSERT,
            ADD BLOCK PREDICATE Security.WorkspaceAccess(WorkspaceId) ON dbo.ApplicationUsageSnapshots AFTER UPDATE
            WITH (STATE = ON, SCHEMABINDING = ON);
            """);
        migrationBuilder.Sql("""
            CREATE SECURITY POLICY Security.ApplicationUsageRowsBoundary
            ADD FILTER PREDICATE Security.WorkspaceAccess(WorkspaceId) ON dbo.ApplicationUsageRows,
            ADD BLOCK PREDICATE Security.WorkspaceAccess(WorkspaceId) ON dbo.ApplicationUsageRows AFTER INSERT,
            ADD BLOCK PREDICATE Security.WorkspaceAccess(WorkspaceId) ON dbo.ApplicationUsageRows AFTER UPDATE
            WITH (STATE = ON, SCHEMABINDING = ON);
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP SECURITY POLICY Security.ApplicationUsageRowsBoundary;
            DROP SECURITY POLICY Security.ApplicationUsageSnapshotsBoundary;
            """);

        migrationBuilder.DropTable(
            name: "ApplicationUsageRows");

        migrationBuilder.DropTable(
            name: "ApplicationUsageSnapshots");
    }
}
