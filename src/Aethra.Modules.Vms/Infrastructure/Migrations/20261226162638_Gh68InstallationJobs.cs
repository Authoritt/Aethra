using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aethra.Modules.Vms.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class Gh68InstallationJobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "installation_jobs",
                schema: "vms",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    vm_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    central_url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    container_runtime = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    install_container_runtime = table.Column<bool>(type: "boolean", nullable: false),
                    expected_host_key_fingerprint = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    lease_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_installation_jobs", x => x.id);
                    table.ForeignKey(
                        name: "FK_installation_jobs_vms_vm_id",
                        column: x => x.vm_id,
                        principalSchema: "vms",
                        principalTable: "vms",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_installation_jobs_status_created",
                schema: "vms",
                table: "installation_jobs",
                columns: new[] { "status", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ux_installation_jobs_vm_active",
                schema: "vms",
                table: "installation_jobs",
                column: "vm_id",
                unique: true,
                filter: "status IN ('Pending', 'Running')");

            // Hasta ahora la cola vivía en memoria: al migrar, el proceso que la tenía ya no existe, así que
            // toda VM en 'Installing' es una instalación perdida. Se declara fallida para poder reintentarla.
            migrationBuilder.Sql("""
                UPDATE vms.vms
                SET install_status = 'Failed',
                    install_log = install_log || E'\ninstall_failed code=install_interrupted message=El proceso se reinició antes de terminar la instalación.'
                WHERE install_status = 'Installing';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "installation_jobs",
                schema: "vms");
        }
    }
}
