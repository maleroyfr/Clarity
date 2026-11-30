using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Clarity.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261130214753_AlignApplicationUsageIdentityCollation : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>(
            name: "AppId",
            table: "ApplicationUsageRows",
            type: "varchar(36)",
            unicode: false,
            maxLength: 36,
            nullable: true,
            collation: "Latin1_General_100_BIN2",
            oldClrType: typeof(string),
            oldType: "varchar(36)",
            oldUnicode: false,
            oldMaxLength: 36,
            oldNullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>(
            name: "AppId",
            table: "ApplicationUsageRows",
            type: "varchar(36)",
            unicode: false,
            maxLength: 36,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "varchar(36)",
            oldUnicode: false,
            oldMaxLength: 36,
            oldNullable: true,
            oldCollation: "Latin1_General_100_BIN2");
    }
}
