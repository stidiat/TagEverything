using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TagEverything.Core.Data;

namespace TagEverything.Core.Migrations;

[DbContext(typeof(LibraryDbContext))]
[Migration("20261201000300_PreviewImageGallery")]
public sealed class PreviewImageGallery : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.AddColumn<byte[]>(
        name: "PreviewImagesData", table: "Files", type: "BLOB", nullable: true);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("ALTER TABLE Files DROP COLUMN PreviewImagesData;");
}
