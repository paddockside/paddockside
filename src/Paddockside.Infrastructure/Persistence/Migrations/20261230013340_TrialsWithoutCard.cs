using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Paddockside.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TrialsWithoutCard : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CardAskedAt",
                table: "Tenants",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CardAskedTo",
                table: "Tenants",
                type: "nvarchar(320)",
                maxLength: 320,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CardLinkToken",
                table: "Tenants",
                type: "varchar(100)",
                unicode: false,
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TrialReminder",
                table: "Tenants",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "None");

            migrationBuilder.CreateIndex(
                name: "IX_Tenants_CardLinkToken",
                table: "Tenants",
                column: "CardLinkToken",
                unique: true,
                filter: "[CardLinkToken] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Tenants_CardLinkToken",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "CardAskedAt",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "CardAskedTo",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "CardLinkToken",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "TrialReminder",
                table: "Tenants");
        }
    }
}
