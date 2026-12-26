using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aethra.Modules.Services.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class Gh71BindingRevocationState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "last_error",
                schema: "services",
                table: "service_bindings",
                type: "character varying(1024)",
                maxLength: 1024,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "last_error_code",
                schema: "services",
                table: "service_bindings",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "lease_until",
                schema: "services",
                table: "service_bindings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "next_attempt_at",
                schema: "services",
                table: "service_bindings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "operation_attempts",
                schema: "services",
                table: "service_bindings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "revision",
                schema: "services",
                table: "service_bindings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "revoke_requested_at",
                schema: "services",
                table: "service_bindings",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "last_error",
                schema: "services",
                table: "service_bindings");

            migrationBuilder.DropColumn(
                name: "last_error_code",
                schema: "services",
                table: "service_bindings");

            migrationBuilder.DropColumn(
                name: "lease_until",
                schema: "services",
                table: "service_bindings");

            migrationBuilder.DropColumn(
                name: "next_attempt_at",
                schema: "services",
                table: "service_bindings");

            migrationBuilder.DropColumn(
                name: "operation_attempts",
                schema: "services",
                table: "service_bindings");

            migrationBuilder.DropColumn(
                name: "revision",
                schema: "services",
                table: "service_bindings");

            migrationBuilder.DropColumn(
                name: "revoke_requested_at",
                schema: "services",
                table: "service_bindings");
        }
    }
}
