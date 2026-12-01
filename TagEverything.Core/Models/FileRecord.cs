using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace TagEverything.Core.Models
{
    public class FileRecord : INotifyPropertyChanged
    {
        public int Id { get; set; }
        private string _originalName = string.Empty;
        public string OriginalName
        {
            get => _originalName;
            set { _originalName = value; FileExtension = GetFileExtension(value); }
        }
        public string SavedName { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public long Size { get; set; }
        public string FileExtension { get; private set; } = string.Empty;
        public static string GetFileExtension(string name) => System.IO.Path.GetExtension(name).TrimStart('.');
        [System.ComponentModel.DataAnnotations.Schema.NotMapped]
        public string FileType => string.IsNullOrEmpty(GetFileExtension(OriginalName))
            ? "无扩展名" : GetFileExtension(OriginalName).ToUpperInvariant();
        public string Hash { get; set; } = string.Empty;
        public string? FileIdentity { get; set; }
        public bool IsMissing { get; set; }

        [System.ComponentModel.DataAnnotations.Schema.NotMapped]
        public string DisplayName => IsMissing ? $"{OriginalName}（文件缺失）" : OriginalName;
        [System.ComponentModel.DataAnnotations.Schema.NotMapped]
        public string? AvailableRelativePath => IsMissing ? null : RelativePath;
        public ulong PHash { get; set; }
        public bool IsVideo { get; set; }
        public double? MediaDurationSeconds { get; private set; }
        public bool HasVisualFeatures { get; private set; }
        public string? VisualHashesJson { get; private set; }
        public DateTime AddedAt { get; set; } = DateTime.UtcNow;
        public DateTime FileCreationTime { get; set; }
        [System.ComponentModel.DataAnnotations.Schema.NotMapped]
        public DateTime LocalCreationTime => DateTime.SpecifyKind(FileCreationTime, DateTimeKind.Utc).ToLocalTime();
        public DateTime FileModificationTime { get; set; }
        public string MetadataJson { get; set; } = string.Empty;
        [System.ComponentModel.DataAnnotations.Schema.NotMapped]
        public string? PreviewWarning
        {
            get
            {
                try
                {
                    var metadata = Newtonsoft.Json.Linq.JObject.Parse(MetadataJson);
                    var error = metadata["PreviewError"] as Newtonsoft.Json.Linq.JObject;
                    return error?["Message"]?.ToString() is { Length: > 0 } message ? "预览提示：" + message : null;
                }
                catch (Newtonsoft.Json.JsonException) { return null; }
            }
        }
        public byte[]? Thumbnail { get; set; }
        public byte[]? PreviewImagesData { get; set; }
        [System.ComponentModel.DataAnnotations.Schema.NotMapped]
        public string PreviewRevision => $"{Hash}|{PHash}|{FileModificationTime.Ticks}|{MetadataJson.GetHashCode()}";

        private bool _isSelected;
        // This property is ignored by EF Core and used purely for UI binding state
        [System.ComponentModel.DataAnnotations.Schema.NotMapped]
        public bool IsSelected 
        { 
            get => _isSelected; 
            set 
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    OnPropertyChanged();
                }
            }
        }

        public ICollection<Tag> Tags { get; set; } = new List<Tag>();

        // Keep the object and its selection bindings alive when a catalog page refreshes.
        public void UpdateFrom(FileRecord source)
        {
            OriginalName = source.OriginalName;
            SavedName = source.SavedName;
            RelativePath = source.RelativePath;
            Size = source.Size;
            Hash = source.Hash;
            FileIdentity = source.FileIdentity;
            IsMissing = source.IsMissing;
            PHash = source.PHash;
            IsVideo = source.IsVideo;
            AddedAt = source.AddedAt;
            FileCreationTime = source.FileCreationTime;
            FileModificationTime = source.FileModificationTime;
            MetadataJson = source.MetadataJson;
            Tags = source.Tags;
            OnPropertyChanged(string.Empty);
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
