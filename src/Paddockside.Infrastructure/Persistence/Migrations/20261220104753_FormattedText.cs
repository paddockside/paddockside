using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Paddockside.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class FormattedText : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BodyHtml",
                table: "StreamItems",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BodyHtml",
                table: "Mailouts",
                type: "nvarchar(max)",
                maxLength: 80000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BodyHtml",
                table: "MailoutAnswers",
                type: "nvarchar(max)",
                maxLength: 80000,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BodyHtml",
                table: "StreamItems");

            migrationBuilder.DropColumn(
                name: "BodyHtml",
                table: "Mailouts");

            migrationBuilder.DropColumn(
                name: "BodyHtml",
                table: "MailoutAnswers");
        }
    }
}
