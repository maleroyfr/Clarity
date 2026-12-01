using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Clarity.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261201000954_ApplicationPriority : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "Priority",
            table: "Assessments",
            type: "int",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ResponsibleOwner",
            table: "Assessments",
            type: "nvarchar(200)",
            maxLength: 200,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "Priority",
            table: "Assessments");

        migrationBuilder.DropColumn(
            name: "ResponsibleOwner",
            table: "Assessments");
    }
}
