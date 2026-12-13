using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IoT.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSmartHomeIntegration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "smart_home_account_links",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ExternalAgentUserId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ReportStateEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    EventAccessTokenProtected = table.Column<string>(type: "text", nullable: true),
                    EventRefreshTokenProtected = table.Column<string>(type: "text", nullable: true),
                    EventTokenExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EventEndpointUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    LinkedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastUsedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RevokedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_smart_home_account_links", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "smart_home_oauth_codes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    AccountLinkId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientId = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    CodeHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RedirectUri = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    Scope = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    CodeChallenge = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    CodeChallengeMethod = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ConsumedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_smart_home_oauth_codes", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "smart_home_refresh_tokens",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    AccountLinkId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientId = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SecurityStampSnapshot = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ConsumedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RevokedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_smart_home_refresh_tokens", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_smart_home_account_links_TenantId_RevokedAtUtc",
                table: "smart_home_account_links",
                columns: new[] { "TenantId", "RevokedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_smart_home_account_links_TenantId_UserId_Provider",
                table: "smart_home_account_links",
                columns: new[] { "TenantId", "UserId", "Provider" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_smart_home_oauth_codes_CodeHash",
                table: "smart_home_oauth_codes",
                column: "CodeHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_smart_home_oauth_codes_TenantId_AccountLinkId",
                table: "smart_home_oauth_codes",
                columns: new[] { "TenantId", "AccountLinkId" });

            migrationBuilder.CreateIndex(
                name: "IX_smart_home_refresh_tokens_TenantId_AccountLinkId",
                table: "smart_home_refresh_tokens",
                columns: new[] { "TenantId", "AccountLinkId" });

            migrationBuilder.CreateIndex(
                name: "IX_smart_home_refresh_tokens_TokenHash",
                table: "smart_home_refresh_tokens",
                column: "TokenHash",
                unique: true);

            // RLS por TENANT (ADR-003, política tenant_isolation estándar) para las tres tablas de
            // vinculación domótica OAuth 2.0 (Google Home, Amazon Alexa, Samsung SmartThings).
            // La rama de sistema (app.is_system_session = 'true') permite el canje/rotación en
            // /oauth/token antes de conocer el tenant y el despacho proactivo de IoT.Worker, mientras
            // que las sesiones de usuario quedan estrictamente acotadas a app.tenant_id.
            migrationBuilder.Sql(@"
DO $$
DECLARE
    t text;
    tables text[] := ARRAY[
        'smart_home_account_links',
        'smart_home_oauth_codes',
        'smart_home_refresh_tokens'
    ];
BEGIN
    FOREACH t IN ARRAY tables LOOP
        EXECUTE format('ALTER TABLE %I ENABLE ROW LEVEL SECURITY;', t);
        EXECUTE format('ALTER TABLE %I FORCE ROW LEVEL SECURITY;', t);
        EXECUTE format('DROP POLICY IF EXISTS tenant_isolation_%I ON %I;', t, t);
        EXECUTE format($p$
            CREATE POLICY tenant_isolation_%I ON %I FOR ALL
            USING (
                current_setting('app.is_system_session', true) = 'true'
                OR ""TenantId"" = NULLIF(current_setting('app.tenant_id', true), '')::uuid
            )
            WITH CHECK (
                current_setting('app.is_system_session', true) = 'true'
                OR ""TenantId"" = NULLIF(current_setting('app.tenant_id', true), '')::uuid
            );
        $p$, t, t);
    END LOOP;
END $$;
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
DROP POLICY IF EXISTS tenant_isolation_smart_home_account_links ON smart_home_account_links;
DROP POLICY IF EXISTS tenant_isolation_smart_home_oauth_codes ON smart_home_oauth_codes;
DROP POLICY IF EXISTS tenant_isolation_smart_home_refresh_tokens ON smart_home_refresh_tokens;
");

            migrationBuilder.DropTable(
                name: "smart_home_account_links");

            migrationBuilder.DropTable(
                name: "smart_home_oauth_codes");

            migrationBuilder.DropTable(
                name: "smart_home_refresh_tokens");
        }
    }
}
