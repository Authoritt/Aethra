using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aethra.Modules.Cloudflare.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class DnsRecordPendingSync : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "next_sync_at",
                schema: "cloudflare",
                table: "dns_records",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "pending_operation",
                schema: "cloudflare",
                table: "dns_records",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "sync_attempts",
                schema: "cloudflare",
                table: "dns_records",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "sync_version",
                schema: "cloudflare",
                table: "dns_records",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "ix_dns_records_pending_sync",
                schema: "cloudflare",
                table: "dns_records",
                column: "next_sync_at",
                filter: "pending_operation IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_dns_records_pending_sync",
                schema: "cloudflare",
                table: "dns_records");

            migrationBuilder.DropColumn(
                name: "next_sync_at",
                schema: "cloudflare",
                table: "dns_records");

            migrationBuilder.DropColumn(
                name: "pending_operation",
                schema: "cloudflare",
                table: "dns_records");

            migrationBuilder.DropColumn(
                name: "sync_attempts",
                schema: "cloudflare",
                table: "dns_records");

            migrationBuilder.DropColumn(
                name: "sync_version",
                schema: "cloudflare",
                table: "dns_records");
        }
    }
}
