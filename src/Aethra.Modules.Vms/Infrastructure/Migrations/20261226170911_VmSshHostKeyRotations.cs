using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aethra.Modules.Vms.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class VmSshHostKeyRotations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ssh_host_key_rotations",
                schema: "vms",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    vm_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    previous_fingerprint = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    new_fingerprint = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    actor_type = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    actor_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    surface = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    rotated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ssh_host_key_rotations", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_ssh_host_key_rotations_vm_rotated_at",
                schema: "vms",
                table: "ssh_host_key_rotations",
                columns: new[] { "vm_id", "rotated_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ssh_host_key_rotations",
                schema: "vms");
        }
    }
}
