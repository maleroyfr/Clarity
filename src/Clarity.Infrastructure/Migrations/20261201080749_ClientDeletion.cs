using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Clarity.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261201080749_ClientDeletion : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "DeletedAtUtc",
            table: "ClientWorkspaces",
            type: "datetimeoffset",
            nullable: true);
        // The application may only delete a client's members and connections once the client is a deletion tombstone,
        // and may only delete the tombstone itself, never an active or archived client.
        migrationBuilder.Sql("""
            CREATE FUNCTION Security.RetiredWorkspace(@WorkspaceId uniqueidentifier)
            RETURNS TABLE WITH SCHEMABINDING AS RETURN
            SELECT 1 AS Allowed FROM dbo.ClientWorkspaces w WHERE w.Id = @WorkspaceId AND w.Status = 2;
            """);
        migrationBuilder.Sql("""
            CREATE FUNCTION Security.RetiredWorkspaceRow(@Status int)
            RETURNS TABLE WITH SCHEMABINDING AS RETURN
            SELECT 1 AS Allowed WHERE @Status = 2;
            """);
        migrationBuilder.Sql("""
            ALTER SECURITY POLICY Security.ClientBoundary
            ADD BLOCK PREDICATE Security.RetiredWorkspaceRow(Status) ON dbo.ClientWorkspaces BEFORE DELETE,
            ADD BLOCK PREDICATE Security.RetiredWorkspace(WorkspaceId) ON dbo.Members BEFORE DELETE;
            """);
        migrationBuilder.Sql("""
            ALTER SECURITY POLICY Security.ConnectionsBoundary
            ADD BLOCK PREDICATE Security.RetiredWorkspace(WorkspaceId) ON dbo.Connections BEFORE DELETE;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER SECURITY POLICY Security.ClientBoundary
            DROP BLOCK PREDICATE ON dbo.ClientWorkspaces BEFORE DELETE,
            DROP BLOCK PREDICATE ON dbo.Members BEFORE DELETE;
            """);
        migrationBuilder.Sql("ALTER SECURITY POLICY Security.ConnectionsBoundary DROP BLOCK PREDICATE ON dbo.Connections BEFORE DELETE;");
        migrationBuilder.Sql("DROP FUNCTION Security.RetiredWorkspaceRow;");
        migrationBuilder.Sql("DROP FUNCTION Security.RetiredWorkspace;");
        migrationBuilder.DropColumn(
            name: "DeletedAtUtc",
            table: "ClientWorkspaces");
    }
}
