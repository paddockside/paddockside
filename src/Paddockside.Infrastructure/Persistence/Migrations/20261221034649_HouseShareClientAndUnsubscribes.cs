using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Paddockside.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class HouseShareClientAndUnsubscribes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "UnsubscribedAt",
                table: "MailoutRecipients",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ListUnsubscribes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ClientListId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PartyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MailoutId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ListUnsubscribes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ListUnsubscribes_Parties_PartyId",
                        column: x => x.PartyId,
                        principalTable: "Parties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ListUnsubscribes_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SocialTakenOffs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SocialEventId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PartyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    At = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SocialTakenOffs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SocialTakenOffs_Parties_PartyId",
                        column: x => x.PartyId,
                        principalTable: "Parties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SocialTakenOffs_SocialEvents_SocialEventId",
                        column: x => x.SocialEventId,
                        principalTable: "SocialEvents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SocialTakenOffs_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ListUnsubscribes_ClientListId_PartyId",
                table: "ListUnsubscribes",
                columns: new[] { "ClientListId", "PartyId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ListUnsubscribes_PartyId",
                table: "ListUnsubscribes",
                column: "PartyId");

            migrationBuilder.CreateIndex(
                name: "IX_ListUnsubscribes_TenantId",
                table: "ListUnsubscribes",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_SocialTakenOffs_PartyId",
                table: "SocialTakenOffs",
                column: "PartyId");

            migrationBuilder.CreateIndex(
                name: "IX_SocialTakenOffs_SocialEventId_PartyId",
                table: "SocialTakenOffs",
                columns: new[] { "SocialEventId", "PartyId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SocialTakenOffs_TenantId",
                table: "SocialTakenOffs",
                column: "TenantId");

            // The house share is held by the business's racing@ client (Laurel Oak, David 21 Dec 2026): where exactly one client
            // has that address, it takes over the house's shares, past and present. Its own "share to confirm" links on those
            // horses go first, so it isn't listed twice.
            migrationBuilder.Sql("""
                DECLARE @moves TABLE (TenantId uniqueidentifier, NewId uniqueidentifier, OldId uniqueidentifier NULL);
                WITH racing AS (
                    SELECT p.TenantId, p.Id FROM Parties p
                    WHERE EXISTS (SELECT 1 FROM PartyContacts c WHERE c.PartyId = p.Id AND c.Kind = 'Email' AND LOWER(c.Value) = 'racing@laureloak.com.au')
                ), single AS (
                    SELECT TenantId FROM racing GROUP BY TenantId HAVING COUNT(*) = 1
                )
                INSERT @moves (TenantId, NewId, OldId)
                SELECT t.Id, r.Id, t.HousePartyId FROM Tenants t JOIN single s ON s.TenantId = t.Id JOIN racing r ON r.TenantId = t.Id
                WHERE t.HousePartyId IS NULL OR t.HousePartyId <> r.Id;

                DELETE i FROM ManagedInterests i JOIN @moves m ON i.PartyId = m.NewId
                WHERE i.State = 'Pending' AND i.Units = 0
                  AND EXISTS (SELECT 1 FROM ManagedInterests h WHERE h.PartyId = m.OldId AND h.ManagementPeriodId = i.ManagementPeriodId)
                  AND NOT EXISTS (SELECT 1 FROM ManagedInterests d WHERE d.DerivedFromId = i.Id);

                UPDATE i SET PartyId = m.NewId FROM ManagedInterests i JOIN @moves m ON i.PartyId = m.OldId;
                UPDATE t SET HousePartyId = m.NewId FROM Tenants t JOIN @moves m ON m.TenantId = t.Id;
                """);

            // Every owner on an existing horse whose share was still to confirm (a Relenta import's 0% link) is confirmed at 0%,
            // with no welcome email (David, 21 Dec 2026). Done here, outside the app, so no invitation is queued.
            migrationBuilder.Sql("UPDATE ManagedInterests SET State = 'Active' WHERE State = 'Pending' AND Units = 0;");

            // Unsubscribes before today: which email they came from isn't known, so they go on the lists the person is on now.
            migrationBuilder.Sql("""
                INSERT INTO ListUnsubscribes (Id, TenantId, ClientListId, PartyId, MailoutId, At)
                SELECT NEWID(), l.TenantId, l.Id, m.PartyId, NULL, p.UnsubscribedAt
                FROM ClientListMembers m JOIN ClientLists l ON l.Id = m.ClientListId JOIN Parties p ON p.Id = m.PartyId
                WHERE p.UnsubscribedAt IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ListUnsubscribes");

            migrationBuilder.DropTable(
                name: "SocialTakenOffs");

            migrationBuilder.DropColumn(
                name: "UnsubscribedAt",
                table: "MailoutRecipients");
        }
    }
}
