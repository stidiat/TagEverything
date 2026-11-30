using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Models;
using TagEverything.Core.Services;

namespace TagEverything.Core.Data
{
    public class LibraryDbContext : DbContext
    {
        public const string DurationSql = "CASE WHEN json_valid(MetadataJson) THEN CASE WHEN json_type(MetadataJson, '$.Duration') IN ('integer','real') AND CAST(json_extract(MetadataJson, '$.Duration') AS REAL) > 0 THEN CAST(json_extract(MetadataJson, '$.Duration') AS REAL) ELSE NULL END ELSE NULL END";
        public const string VisualSql = "CASE WHEN PHash <> 0 THEN 1 WHEN json_valid(MetadataJson) THEN CASE WHEN json_array_length(MetadataJson, '$.DHashes') > 0 THEN 1 ELSE 0 END ELSE 0 END";
        public const string HashesSql = "CASE WHEN json_valid(MetadataJson) THEN CASE WHEN json_type(MetadataJson, '$.DHashes') = 'array' THEN json_extract(MetadataJson, '$.DHashes') ELSE NULL END ELSE NULL END";
        public DbSet<FileRecord> Files { get; set; } = null!;
        public DbSet<Tag> Tags { get; set; } = null!;

        private readonly string? _libraryPath;

        public LibraryDbContext(string libraryPath)
        {
            _libraryPath = libraryPath;
        }

        public LibraryDbContext(DbContextOptions<LibraryDbContext> options) : base(options)
        {
        }

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            if (!optionsBuilder.IsConfigured && _libraryPath != null)
            {
                optionsBuilder.UseSqlite(CreateConnectionString(_libraryPath));
            }
        }

        public static string CreateConnectionString(string libraryPath)
        {
            var dataDir = LibraryPaths.Resolve(libraryPath, LibraryPaths.DataDirectory);
            Directory.CreateDirectory(dataDir);

            var currentDbPath = LibraryPaths.Resolve(libraryPath, Path.Combine(LibraryPaths.DataDirectory, "library.db"));
            foreach (var suffix in new[] { "-journal", "-wal", "-shm" })
                LibraryPaths.Internal(libraryPath, "library.db" + suffix);
            if (!File.Exists(currentDbPath))
            {
                var oldDbPath = LibraryPaths.Resolve(libraryPath, "library.db");
                if (File.Exists(oldDbPath)) File.Move(oldDbPath, currentDbPath);
            }

            return new SqliteConnectionStringBuilder
            {
                DataSource = currentDbPath
            }.ToString();
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<FileRecord>().Property(f => f.MediaDurationSeconds).HasComputedColumnSql(DurationSql, false);
            modelBuilder.Entity<FileRecord>().Property(f => f.HasVisualFeatures).HasComputedColumnSql(VisualSql, false);
            modelBuilder.Entity<FileRecord>().Property(f => f.VisualHashesJson).HasComputedColumnSql(HashesSql, false);
            modelBuilder.Entity<FileRecord>().HasIndex(f => new { f.AddedAt, f.Id });
            modelBuilder.Entity<FileRecord>().HasIndex(f => new { f.Size, f.Id });
            modelBuilder.Entity<FileRecord>().HasIndex(f => f.FileIdentity);
            modelBuilder.Entity<FileRecord>().HasIndex(f => new { f.FileCreationTime, f.Id });
            modelBuilder.Entity<FileRecord>().HasIndex(f => new { f.IsMissing, f.IsVideo, f.HasVisualFeatures, f.MediaDurationSeconds });
            modelBuilder.Entity<FileRecord>()
                .HasIndex(f => f.Hash);

            modelBuilder.Entity<FileRecord>()
                .HasIndex(f => f.PHash);
                
            modelBuilder.Entity<Tag>()
                .HasIndex(t => t.Name)
                .IsUnique();

            modelBuilder.Entity<FileRecord>()
                .HasMany(f => f.Tags)
                .WithMany(t => t.Files)
                .UsingEntity(j => j.ToTable("FileTags"));
        }
    }
}
