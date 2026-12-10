namespace TagEverything.Core.Services;

public sealed record FileSearchOptions(string? Extension = null, long? MinimumBytes = null, long? MaximumBytes = null,
    DateTime? CreatedFromUtc = null, DateTime? CreatedBeforeUtc = null, bool OnlyUntagged = false, bool OnlyMissing = false)
{
    public bool HasFilters => Extension != null || MinimumBytes != null || MaximumBytes != null ||
        CreatedFromUtc != null || CreatedBeforeUtc != null || OnlyUntagged || OnlyMissing;
}
