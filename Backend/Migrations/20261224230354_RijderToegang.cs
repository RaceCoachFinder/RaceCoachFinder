using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Backend.Migrations
{
    /// <inheritdoc />
    public partial class RijderToegang : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RijderToegangBetalingId",
                table: "AspNetUsers",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RijderToegangOp",
                table: "AspNetUsers",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RijderToegangReden",
                table: "AspNetUsers",
                type: "TEXT",
                nullable: true);

            // Wie al een account had, is ingeschreven toen het voor rijders helemaal gratis was: die houden toegang
            migrationBuilder.Sql(
                "UPDATE AspNetUsers SET RijderToegangOp = strftime('%Y-%m-%d %H:%M:%S', 'now'), RijderToegangReden = 'bestaand'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RijderToegangBetalingId",
                table: "AspNetUsers");

            migrationBuilder.DropColumn(
                name: "RijderToegangOp",
                table: "AspNetUsers");

            migrationBuilder.DropColumn(
                name: "RijderToegangReden",
                table: "AspNetUsers");
        }
    }
}
