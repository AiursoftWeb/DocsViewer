using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.DocsViewer.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddSeoMetadata : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "LastSeoGeneratedAt",
                table: "LocalizedDocuments",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<string>(
                name: "LocalizedMetaDescription",
                table: "LocalizedDocuments",
                type: "TEXT",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastSeoGeneratedAt",
                table: "Documents",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<string>(
                name: "MetaDescription",
                table: "Documents",
                type: "TEXT",
                maxLength: 300,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastSeoGeneratedAt",
                table: "LocalizedDocuments");

            migrationBuilder.DropColumn(
                name: "LocalizedMetaDescription",
                table: "LocalizedDocuments");

            migrationBuilder.DropColumn(
                name: "LastSeoGeneratedAt",
                table: "Documents");

            migrationBuilder.DropColumn(
                name: "MetaDescription",
                table: "Documents");
        }
    }
}
