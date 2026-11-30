using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TagEverything.Core.Data;

namespace TagEverything.Core.Migrations;

[DbContext(typeof(LibraryDbContext))]
[Migration("20261130000200_QueryIndexesAndTagRevision")]
public sealed class QueryIndexesAndTagRevision : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE Files ADD COLUMN MediaDurationSeconds REAL GENERATED ALWAYS AS (CASE WHEN json_valid(MetadataJson) THEN CASE WHEN json_type(MetadataJson, '$.Duration') IN ('integer','real') AND CAST(json_extract(MetadataJson, '$.Duration') AS REAL) > 0 THEN CAST(json_extract(MetadataJson, '$.Duration') AS REAL) ELSE NULL END ELSE NULL END) VIRTUAL;
            ALTER TABLE Files ADD COLUMN HasVisualFeatures INTEGER GENERATED ALWAYS AS (CASE WHEN PHash <> 0 THEN 1 WHEN json_valid(MetadataJson) THEN CASE WHEN json_array_length(MetadataJson, '$.DHashes') > 0 THEN 1 ELSE 0 END ELSE 0 END) VIRTUAL;
            ALTER TABLE Files ADD COLUMN VisualHashesJson TEXT GENERATED ALWAYS AS (CASE WHEN json_valid(MetadataJson) THEN CASE WHEN json_type(MetadataJson, '$.DHashes') = 'array' THEN json_extract(MetadataJson, '$.DHashes') ELSE NULL END ELSE NULL END) VIRTUAL;
            CREATE INDEX IX_Files_AddedAt_Id ON Files(AddedAt, Id);
            CREATE INDEX IX_Files_Size_Id ON Files(Size, Id);
            CREATE INDEX IX_Files_FileCreationTime_Id ON Files(FileCreationTime, Id);
            CREATE INDEX IX_Files_IsMissing_IsVideo_HasVisualFeatures_MediaDurationSeconds ON Files(IsMissing, IsVideo, HasVisualFeatures, MediaDurationSeconds);
            CREATE INDEX IX_Files_OriginalName_NoCase_Id ON Files(OriginalName COLLATE NOCASE, Id);
            CREATE INDEX IX_Files_FileExtension_NoCase_Id ON Files(FileExtension COLLATE NOCASE, Id);
            CREATE TABLE LibraryState (Id INTEGER PRIMARY KEY CHECK (Id = 1), CacheEpoch TEXT NOT NULL, TagRevision INTEGER NOT NULL DEFAULT 0);
            INSERT INTO LibraryState VALUES (1, lower(hex(randomblob(16))), 0);
            CREATE TRIGGER TagRevision_Insert AFTER INSERT ON Tags BEGIN UPDATE LibraryState SET TagRevision=TagRevision+1 WHERE Id=1; END;
            CREATE TRIGGER TagRevision_Update AFTER UPDATE ON Tags BEGIN UPDATE LibraryState SET TagRevision=TagRevision+1 WHERE Id=1; END;
            CREATE TRIGGER TagRevision_Delete AFTER DELETE ON Tags BEGIN UPDATE LibraryState SET TagRevision=TagRevision+1 WHERE Id=1; END;
            CREATE TRIGGER TagRevision_Link AFTER INSERT ON FileTags BEGIN UPDATE LibraryState SET TagRevision=TagRevision+1 WHERE Id=1; END;
            CREATE TRIGGER TagRevision_Unlink AFTER DELETE ON FileTags BEGIN UPDATE LibraryState SET TagRevision=TagRevision+1 WHERE Id=1; END;
            """);
    }
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER TagRevision_Insert; DROP TRIGGER TagRevision_Update; DROP TRIGGER TagRevision_Delete;
            DROP TRIGGER TagRevision_Link; DROP TRIGGER TagRevision_Unlink; DROP TABLE LibraryState;
            DROP INDEX IX_Files_AddedAt_Id; DROP INDEX IX_Files_Size_Id; DROP INDEX IX_Files_FileCreationTime_Id;
            DROP INDEX IX_Files_IsMissing_IsVideo_HasVisualFeatures_MediaDurationSeconds;
            DROP INDEX IX_Files_OriginalName_NoCase_Id; DROP INDEX IX_Files_FileExtension_NoCase_Id;
            ALTER TABLE Files DROP COLUMN MediaDurationSeconds;
            ALTER TABLE Files DROP COLUMN HasVisualFeatures;
            ALTER TABLE Files DROP COLUMN VisualHashesJson;
            """);
    }
}
