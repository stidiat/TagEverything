using System.IO;

namespace TagEverything.Core.Models
{
    public class FileImportContext
    {
        public string FilePath { get; set; } = string.Empty;
        public bool RegisterInPlace { get; set; }
        public string FileHash { get; set; } = string.Empty;
        public ulong PHash { get; set; }
        public byte[]? Thumbnail { get; set; }
        public byte[]? PreviewImagesData { get; set; }
        public bool IsVideo { get; set; }
        public string MetadataJson { get; set; } = string.Empty;
        public long Size { get; set; }
        public System.DateTime CreationTime { get; set; }
        public System.DateTime LastWriteTime { get; set; }
    }
}
