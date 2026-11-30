namespace TagEverything.Core.Services;

public sealed record FileSearchOptions(string? Extension = null, long? MinimumBytes = null, long? MaximumBytes = null,
    DateTime? CreatedFromUtc = null, DateTime? CreatedBeforeUtc = null)
{
    public bool HasFilters => Extension != null || MinimumBytes != null || MaximumBytes != null || CreatedFromUtc != null || CreatedBeforeUtc != null;
}
