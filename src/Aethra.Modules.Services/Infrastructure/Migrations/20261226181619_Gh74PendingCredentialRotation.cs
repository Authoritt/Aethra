using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aethra.Modules.Services.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class Gh74PendingCredentialRotation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte[]>(
                name: "pending_credentials_cipher",
                schema: "services",
                table: "service_bindings",
                type: "bytea",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "rotation_requested_at",
                schema: "services",
                table: "service_bindings",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "pending_credentials_cipher",
                schema: "services",
                table: "service_bindings");

            migrationBuilder.DropColumn(
                name: "rotation_requested_at",
                schema: "services",
                table: "service_bindings");
        }
    }
}
