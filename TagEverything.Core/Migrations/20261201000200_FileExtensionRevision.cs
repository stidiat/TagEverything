using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TagEverything.Core.Data;

namespace TagEverything.Core.Migrations;

[DbContext(typeof(LibraryDbContext))]
[Migration("20261201000200_FileExtensionRevision")]
public sealed class FileExtensionRevision : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE LibraryState ADD COLUMN ExtensionRevision INTEGER NOT NULL DEFAULT 0;
        CREATE TRIGGER ExtensionRevision_Insert AFTER INSERT ON Files
        BEGIN UPDATE LibraryState SET ExtensionRevision=ExtensionRevision+1 WHERE Id=1; END;
        CREATE TRIGGER ExtensionRevision_Delete AFTER DELETE ON Files
        BEGIN UPDATE LibraryState SET ExtensionRevision=ExtensionRevision+1 WHERE Id=1; END;
        CREATE TRIGGER ExtensionRevision_Update AFTER UPDATE OF FileExtension ON Files
        WHEN OLD.FileExtension <> NEW.FileExtension COLLATE NOCASE
        BEGIN UPDATE LibraryState SET ExtensionRevision=ExtensionRevision+1 WHERE Id=1; END;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TRIGGER ExtensionRevision_Insert;
        DROP TRIGGER ExtensionRevision_Delete;
        DROP TRIGGER ExtensionRevision_Update;
        ALTER TABLE LibraryState DROP COLUMN ExtensionRevision;
        """);
}
