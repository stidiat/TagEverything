using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TagEverything.Core.Data;

namespace TagEverything.Core.Migrations;

[DbContext(typeof(LibraryDbContext))]
[Migration("20261130000100_CatalogSorting")]
public partial class CatalogSorting : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("FileExtension", "Files", "TEXT", nullable: false, defaultValue: "");
        // Strip through the last dot, including names with multiple extensions.
        migrationBuilder.Sql("""
            WITH RECURSIVE extensions(Id, Rest, HasDot) AS (
                SELECT Id, OriginalName, 0 FROM Files
                UNION ALL
                SELECT Id, substr(Rest, instr(Rest, '.') + 1), 1
                FROM extensions WHERE instr(Rest, '.') > 0
            )
            UPDATE Files SET FileExtension = (
                SELECT CASE WHEN HasDot = 0 THEN '' ELSE Rest END
                FROM extensions WHERE extensions.Id = Files.Id AND instr(Rest, '.') = 0
            );
            CREATE INDEX IX_Files_RelativePath_NoCase ON Files(RelativePath COLLATE NOCASE);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP INDEX IX_Files_RelativePath_NoCase;");
        migrationBuilder.Sql("ALTER TABLE Files DROP COLUMN FileExtension;");
    }
}
