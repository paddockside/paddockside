using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Paddockside.Infrastructure.Identity.Migrations
{
    /// <inheritdoc />
    public partial class SalesLeads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "LeadId",
                schema: "identity",
                table: "SupportConversations",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SalesLeads",
                schema: "identity",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Source = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Business = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Email = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: true),
                    Phone = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    Horses = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    Message = table.Column<string>(type: "nvarchar(3000)", maxLength: 3000, nullable: true),
                    Stage = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    StageSince = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    LastEnquiryAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    NextStep = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    NextStepOn = table.Column<DateOnly>(type: "date", nullable: true),
                    LostReason = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    TextOwed = table.Column<bool>(type: "bit", nullable: false),
                    TextTries = table.Column<int>(type: "int", nullable: false),
                    TextNextTry = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    TextedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    TextSid = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true),
                    TextProblem = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    EmailOwed = table.Column<bool>(type: "bit", nullable: false),
                    EmailTries = table.Column<int>(type: "int", nullable: false),
                    EmailNextTry = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    EmailedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SalesLeads", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SalesNotes",
                schema: "identity",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LeadId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Text = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    By = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: false),
                    At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SalesNotes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SalesNotes_SalesLeads_LeadId",
                        column: x => x.LeadId,
                        principalSchema: "identity",
                        principalTable: "SalesLeads",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SupportConversations_LeadId",
                schema: "identity",
                table: "SupportConversations",
                column: "LeadId");

            migrationBuilder.CreateIndex(
                name: "IX_SalesLeads_Email",
                schema: "identity",
                table: "SalesLeads",
                column: "Email");

            migrationBuilder.CreateIndex(
                name: "IX_SalesLeads_Stage_StageSince",
                schema: "identity",
                table: "SalesLeads",
                columns: new[] { "Stage", "StageSince" });

            migrationBuilder.CreateIndex(
                name: "IX_SalesLeads_TenantId",
                schema: "identity",
                table: "SalesLeads",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_SalesLeads_TextSid",
                schema: "identity",
                table: "SalesLeads",
                column: "TextSid");

            migrationBuilder.CreateIndex(
                name: "IX_SalesNotes_LeadId_At",
                schema: "identity",
                table: "SalesNotes",
                columns: new[] { "LeadId", "At" });

            migrationBuilder.AddForeignKey(
                name: "FK_SupportConversations_SalesLeads_LeadId",
                schema: "identity",
                table: "SupportConversations",
                column: "LeadId",
                principalSchema: "identity",
                principalTable: "SalesLeads",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_SupportConversations_SalesLeads_LeadId",
                schema: "identity",
                table: "SupportConversations");

            migrationBuilder.DropTable(
                name: "SalesNotes",
                schema: "identity");

            migrationBuilder.DropTable(
                name: "SalesLeads",
                schema: "identity");

            migrationBuilder.DropIndex(
                name: "IX_SupportConversations_LeadId",
                schema: "identity",
                table: "SupportConversations");

            migrationBuilder.DropColumn(
                name: "LeadId",
                schema: "identity",
                table: "SupportConversations");
        }
    }
}
