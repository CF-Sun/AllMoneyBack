using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AllMoneyBack.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class V002_QaFixes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "client_request_id",
                table: "ledger_record",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<short>(
                name: "attempts",
                table: "job_run",
                type: "smallint",
                nullable: false,
                defaultValue: (short)1);

            migrationBuilder.CreateIndex(
                name: "ux_record_owner_client_req",
                table: "ledger_record",
                columns: new[] { "owner_user_id", "client_request_id" },
                unique: true,
                filter: "client_request_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_record_owner_client_req",
                table: "ledger_record");

            migrationBuilder.DropColumn(
                name: "client_request_id",
                table: "ledger_record");

            migrationBuilder.DropColumn(
                name: "attempts",
                table: "job_run");
        }
    }
}
