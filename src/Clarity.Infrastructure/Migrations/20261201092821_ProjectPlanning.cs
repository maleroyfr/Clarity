using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Clarity.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261201092821_ProjectPlanning : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "PlanItems",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                WorkspaceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ProjectId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Kind = table.Column<int>(type: "int", nullable: false),
                Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                Notes = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                StartDate = table.Column<DateOnly>(type: "date", nullable: true),
                EndDate = table.Column<DateOnly>(type: "date", nullable: true),
                WaveLabel = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                ParentId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                Owner = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                Status = table.Column<int>(type: "int", nullable: false),
                EffortMinutes = table.Column<int>(type: "int", nullable: true),
                Position = table.Column<int>(type: "int", nullable: false),
                Revision = table.Column<long>(type: "bigint", nullable: false),
                OperationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PlanItems", x => new { x.WorkspaceId, x.Id });
                table.UniqueConstraint("AK_PlanItems_WorkspaceId_ProjectId_Id", x => new { x.WorkspaceId, x.ProjectId, x.Id });
                table.ForeignKey(
                    name: "FK_PlanItems_ClientWorkspaces_WorkspaceId",
                    column: x => x.WorkspaceId,
                    principalTable: "ClientWorkspaces",
                    principalColumn: "Id");
                table.ForeignKey(
                    name: "FK_PlanItems_PlanItems_WorkspaceId_ProjectId_ParentId",
                    columns: x => new { x.WorkspaceId, x.ProjectId, x.ParentId },
                    principalTable: "PlanItems",
                    principalColumns: new[] { "WorkspaceId", "ProjectId", "Id" });
                table.ForeignKey(
                    name: "FK_PlanItems_Projects_WorkspaceId_ProjectId",
                    columns: x => new { x.WorkspaceId, x.ProjectId },
                    principalTable: "Projects",
                    principalColumns: new[] { "WorkspaceId", "Id" });
            });

        migrationBuilder.CreateTable(
            name: "PlanDependencies",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                WorkspaceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ProjectId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                PredecessorId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                SuccessorId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PlanDependencies", x => new { x.WorkspaceId, x.Id });
                table.ForeignKey(
                    name: "FK_PlanDependencies_ClientWorkspaces_WorkspaceId",
                    column: x => x.WorkspaceId,
                    principalTable: "ClientWorkspaces",
                    principalColumn: "Id");
                table.ForeignKey(
                    name: "FK_PlanDependencies_PlanItems_WorkspaceId_ProjectId_PredecessorId",
                    columns: x => new { x.WorkspaceId, x.ProjectId, x.PredecessorId },
                    principalTable: "PlanItems",
                    principalColumns: new[] { "WorkspaceId", "ProjectId", "Id" });
                table.ForeignKey(
                    name: "FK_PlanDependencies_PlanItems_WorkspaceId_ProjectId_SuccessorId",
                    columns: x => new { x.WorkspaceId, x.ProjectId, x.SuccessorId },
                    principalTable: "PlanItems",
                    principalColumns: new[] { "WorkspaceId", "ProjectId", "Id" });
            });

        migrationBuilder.CreateIndex(
            name: "IX_PlanDependencies_WorkspaceId_ProjectId_PredecessorId_SuccessorId",
            table: "PlanDependencies",
            columns: new[] { "WorkspaceId", "ProjectId", "PredecessorId", "SuccessorId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_PlanDependencies_WorkspaceId_ProjectId_SuccessorId",
            table: "PlanDependencies",
            columns: new[] { "WorkspaceId", "ProjectId", "SuccessorId" });

        migrationBuilder.CreateIndex(
            name: "IX_PlanItems_WorkspaceId_ProjectId_ParentId",
            table: "PlanItems",
            columns: new[] { "WorkspaceId", "ProjectId", "ParentId" });

        migrationBuilder.CreateIndex(
            name: "IX_PlanItems_WorkspaceId_ProjectId_StartDate",
            table: "PlanItems",
            columns: new[] { "WorkspaceId", "ProjectId", "StartDate" });

        migrationBuilder.CreateIndex(
            name: "IX_PlanItems_WorkspaceId_ProjectId_WaveLabel",
            table: "PlanItems",
            columns: new[] { "WorkspaceId", "ProjectId", "WaveLabel" },
            unique: true,
            filter: "[WaveLabel] IS NOT NULL");

        migrationBuilder.Sql("""
            CREATE SECURITY POLICY Security.PlanItemsBoundary
            ADD FILTER PREDICATE Security.WorkspaceAccess(WorkspaceId) ON dbo.PlanItems,
            ADD BLOCK PREDICATE Security.WorkspaceAccess(WorkspaceId) ON dbo.PlanItems AFTER INSERT,
            ADD BLOCK PREDICATE Security.WorkspaceAccess(WorkspaceId) ON dbo.PlanItems AFTER UPDATE
            WITH (STATE = ON, SCHEMABINDING = ON);
            """);
        migrationBuilder.Sql("""
            CREATE SECURITY POLICY Security.PlanDependenciesBoundary
            ADD FILTER PREDICATE Security.WorkspaceAccess(WorkspaceId) ON dbo.PlanDependencies,
            ADD BLOCK PREDICATE Security.WorkspaceAccess(WorkspaceId) ON dbo.PlanDependencies AFTER INSERT,
            ADD BLOCK PREDICATE Security.WorkspaceAccess(WorkspaceId) ON dbo.PlanDependencies AFTER UPDATE
            WITH (STATE = ON, SCHEMABINDING = ON);
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP SECURITY POLICY Security.PlanDependenciesBoundary;
            DROP SECURITY POLICY Security.PlanItemsBoundary;
            """);

        migrationBuilder.DropTable(
            name: "PlanDependencies");

        migrationBuilder.DropTable(
            name: "PlanItems");
    }
}
