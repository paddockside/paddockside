using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Paddockside.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ListLeavingReasons : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Reason",
                table: "ListUnsubscribes",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "Unsubscribed");

            // A list holds only people the business can write to (David, 21 Dec 2026). Everyone on a list now who has
            // unsubscribed, or has no email address, comes off it; the list keeps who, why and when. Someone with no
            // email goes back on when an address is added.
            migrationBuilder.Sql("""
                UPDATE u SET Reason = 'NoEmail', MailoutId = NULL, At = SYSDATETIMEOFFSET()
                FROM ListUnsubscribes u
                JOIN ClientListMembers m ON m.ClientListId = u.ClientListId AND m.PartyId = u.PartyId
                JOIN Parties p ON p.Id = m.PartyId
                WHERE p.UnsubscribedAt IS NULL
                  AND NOT EXISTS (SELECT 1 FROM PartyContacts c WHERE c.PartyId = p.Id AND c.Kind = 'Email');

                INSERT INTO ListUnsubscribes (Id, TenantId, ClientListId, PartyId, MailoutId, At, Reason)
                SELECT NEWID(), l.TenantId, m.ClientListId, m.PartyId, NULL,
                       COALESCE(p.UnsubscribedAt, SYSDATETIMEOFFSET()),
                       CASE WHEN p.UnsubscribedAt IS NOT NULL THEN 'Unsubscribed' ELSE 'NoEmail' END
                FROM ClientListMembers m
                JOIN ClientLists l ON l.Id = m.ClientListId
                JOIN Parties p ON p.Id = m.PartyId
                WHERE (p.UnsubscribedAt IS NOT NULL OR NOT EXISTS (SELECT 1 FROM PartyContacts c WHERE c.PartyId = p.Id AND c.Kind = 'Email'))
                  AND NOT EXISTS (SELECT 1 FROM ListUnsubscribes u WHERE u.ClientListId = m.ClientListId AND u.PartyId = m.PartyId);

                DELETE m
                FROM ClientListMembers m
                JOIN Parties p ON p.Id = m.PartyId
                WHERE p.UnsubscribedAt IS NOT NULL
                   OR NOT EXISTS (SELECT 1 FROM PartyContacts c WHERE c.PartyId = p.Id AND c.Kind = 'Email');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Reason",
                table: "ListUnsubscribes");
        }
    }
}
