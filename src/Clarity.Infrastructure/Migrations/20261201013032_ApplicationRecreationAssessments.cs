using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Clarity.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261201013032_ApplicationRecreationAssessments : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_ReviewFlags_WorkspaceId_ProjectId_Kind_ObjectId",
            table: "ReviewFlags");

        migrationBuilder.DropIndex(
            name: "IX_Assessments_WorkspaceId_ProjectId_ObjectId_Kind_Revision",
            table: "Assessments");

        migrationBuilder.AddColumn<Guid>(
            name: "TargetEnvironmentId",
            table: "ReviewFlags",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "PreparationAction",
            table: "Assessments",
            type: "int",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Prerequisites",
            table: "Assessments",
            type: "nvarchar(1000)",
            maxLength: 1000,
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "TargetEnvironmentId",
            table: "Assessments",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "VerificationValue",
            table: "Assessments",
            type: "int",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_ReviewFlags_WorkspaceId_ProjectId_Kind_ObjectId",
            table: "ReviewFlags",
            columns: new[] { "WorkspaceId", "ProjectId", "Kind", "ObjectId" },
            unique: true,
            filter: "[TargetEnvironmentId] IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_ReviewFlags_WorkspaceId_ProjectId_Kind_ObjectId_TargetEnvironmentId",
            table: "ReviewFlags",
            columns: new[] { "WorkspaceId", "ProjectId", "Kind", "ObjectId", "TargetEnvironmentId" },
            unique: true,
            filter: "[TargetEnvironmentId] IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_ReviewFlags_WorkspaceId_ProjectId_TargetEnvironmentId",
            table: "ReviewFlags",
            columns: new[] { "WorkspaceId", "ProjectId", "TargetEnvironmentId" });

        migrationBuilder.CreateIndex(
            name: "IX_Assessments_WorkspaceId_ProjectId_ObjectId_Kind_Revision",
            table: "Assessments",
            columns: new[] { "WorkspaceId", "ProjectId", "ObjectId", "Kind", "Revision" },
            unique: true,
            filter: "[TargetEnvironmentId] IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Assessments_WorkspaceId_ProjectId_ObjectId_Kind_TargetEnvironmentId_Revision",
            table: "Assessments",
            columns: new[] { "WorkspaceId", "ProjectId", "ObjectId", "Kind", "TargetEnvironmentId", "Revision" },
            unique: true,
            filter: "[TargetEnvironmentId] IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Assessments_WorkspaceId_ProjectId_TargetEnvironmentId",
            table: "Assessments",
            columns: new[] { "WorkspaceId", "ProjectId", "TargetEnvironmentId" });

        migrationBuilder.AddForeignKey(
            name: "FK_Assessments_Environments_WorkspaceId_ProjectId_TargetEnvironmentId",
            table: "Assessments",
            columns: new[] { "WorkspaceId", "ProjectId", "TargetEnvironmentId" },
            principalTable: "Environments",
            principalColumns: new[] { "WorkspaceId", "ProjectId", "Id" });

        migrationBuilder.AddForeignKey(
            name: "FK_ReviewFlags_Environments_WorkspaceId_ProjectId_TargetEnvironmentId",
            table: "ReviewFlags",
            columns: new[] { "WorkspaceId", "ProjectId", "TargetEnvironmentId" },
            principalTable: "Environments",
            principalColumns: new[] { "WorkspaceId", "ProjectId", "Id" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_Assessments_Environments_WorkspaceId_ProjectId_TargetEnvironmentId",
            table: "Assessments");

        migrationBuilder.DropForeignKey(
            name: "FK_ReviewFlags_Environments_WorkspaceId_ProjectId_TargetEnvironmentId",
            table: "ReviewFlags");

        migrationBuilder.DropIndex(
            name: "IX_ReviewFlags_WorkspaceId_ProjectId_Kind_ObjectId",
            table: "ReviewFlags");

        migrationBuilder.DropIndex(
            name: "IX_ReviewFlags_WorkspaceId_ProjectId_Kind_ObjectId_TargetEnvironmentId",
            table: "ReviewFlags");

        migrationBuilder.DropIndex(
            name: "IX_ReviewFlags_WorkspaceId_ProjectId_TargetEnvironmentId",
            table: "ReviewFlags");

        migrationBuilder.DropIndex(
            name: "IX_Assessments_WorkspaceId_ProjectId_ObjectId_Kind_Revision",
            table: "Assessments");

        migrationBuilder.DropIndex(
            name: "IX_Assessments_WorkspaceId_ProjectId_ObjectId_Kind_TargetEnvironmentId_Revision",
            table: "Assessments");

        migrationBuilder.DropIndex(
            name: "IX_Assessments_WorkspaceId_ProjectId_TargetEnvironmentId",
            table: "Assessments");

        migrationBuilder.DropColumn(
            name: "TargetEnvironmentId",
            table: "ReviewFlags");

        migrationBuilder.DropColumn(
            name: "PreparationAction",
            table: "Assessments");

        migrationBuilder.DropColumn(
            name: "Prerequisites",
            table: "Assessments");

        migrationBuilder.DropColumn(
            name: "TargetEnvironmentId",
            table: "Assessments");

        migrationBuilder.DropColumn(
            name: "VerificationValue",
            table: "Assessments");

        migrationBuilder.CreateIndex(
            name: "IX_ReviewFlags_WorkspaceId_ProjectId_Kind_ObjectId",
            table: "ReviewFlags",
            columns: new[] { "WorkspaceId", "ProjectId", "Kind", "ObjectId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Assessments_WorkspaceId_ProjectId_ObjectId_Kind_Revision",
            table: "Assessments",
            columns: new[] { "WorkspaceId", "ProjectId", "ObjectId", "Kind", "Revision" },
            unique: true);
    }
}
