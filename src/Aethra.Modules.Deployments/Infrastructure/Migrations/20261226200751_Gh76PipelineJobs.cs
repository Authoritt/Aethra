using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Aethra.Modules.Deployments.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class Gh76PipelineJobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "pipeline_jobs",
                schema: "deployments",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    target_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    concurrency_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    available_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    lease_token = table.Column<Guid>(type: "uuid", nullable: true),
                    lease_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    waiting_since = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pipeline_jobs", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_pipeline_jobs_key_order",
                schema: "deployments",
                table: "pipeline_jobs",
                columns: new[] { "kind", "concurrency_key", "id" });

            migrationBuilder.CreateIndex(
                name: "ux_pipeline_jobs_leased_key",
                schema: "deployments",
                table: "pipeline_jobs",
                columns: new[] { "kind", "concurrency_key" },
                unique: true,
                filter: "lease_token IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ux_pipeline_jobs_target",
                schema: "deployments",
                table: "pipeline_jobs",
                columns: new[] { "kind", "target_id" },
                unique: true);

            // Lo que la cola en memoria dejó huérfano. No se encola: desplegar ahora una imagen pedida
            // hace días podría pisar una versión posterior. Se cierra como fallido y el operador decide.
            // El margen de una hora evita tocar lo que un proceso aún vivo pueda estar ejecutando.
            foreach (var (table, active) in new[]
            {
                ("builds", "'Queued', 'Cloning', 'Building', 'Pushing'"),
                ("deployments", "'Pending', 'Pulling', 'Starting', 'Healthcheck', 'Swapping'"),
            })
            {
                migrationBuilder.Sql($"""
                    UPDATE deployments.{table}
                    SET failed_at_stage = status,
                        status = 'Failed',
                        finished_at = now(),
                        error_code = 'interrupted',
                        error_message = 'Quedó sin ejecutar o a medias al reiniciarse el central. Vuelva a lanzarlo si aún hace falta.'
                    WHERE status IN ({active}) AND created_at < now() - interval '1 hour';
                    """);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "pipeline_jobs",
                schema: "deployments");
        }
    }
}
