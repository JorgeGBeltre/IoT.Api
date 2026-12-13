using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IoT.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddUserGoogleSubjectId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "GoogleSubjectId",
                table: "users",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_users_GoogleSubjectId",
                table: "users",
                column: "GoogleSubjectId");

            migrationBuilder.CreateIndex(
                name: "IX_users_TenantId_GoogleSubjectId",
                table: "users",
                columns: new[] { "TenantId", "GoogleSubjectId" },
                unique: true,
                filter: "\"GoogleSubjectId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_users_GoogleSubjectId",
                table: "users");

            migrationBuilder.DropIndex(
                name: "IX_users_TenantId_GoogleSubjectId",
                table: "users");

            migrationBuilder.DropColumn(
                name: "GoogleSubjectId",
                table: "users");
        }
    }
}
