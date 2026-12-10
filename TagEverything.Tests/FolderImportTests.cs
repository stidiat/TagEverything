using TagEverything.Core.Services;

namespace TagEverything.Tests;

public class FolderImportTests
{
    [Fact]
    public async Task Discovery_IncludesNestedFilesOnceAndSkipsLibraryData()
    {
        await using var fixture = new TestLibrary();
        var source = Path.Combine(fixture.Root, "source");
        var nested = Path.Combine(source, "nested");
        var library = Path.Combine(source, "library");
        var internalData = Path.Combine(nested, "TagEverythingData");
        foreach (var directory in new[] { nested, library, internalData }) Directory.CreateDirectory(directory);
        var first = Path.Combine(source, "first.txt");
        var second = Path.Combine(nested, "second.txt");
        await File.WriteAllBytesAsync(first, [1, 2, 3]);
        await File.WriteAllBytesAsync(second, [4, 5]);
        await File.WriteAllBytesAsync(Path.Combine(library, "excluded.txt"), [6]);
        await File.WriteAllBytesAsync(Path.Combine(internalData, "library.db"), [7]);

        var result = FolderImportDiscovery.Discover([source, nested, second], library);

        Assert.Equal(new[] { first, second }.Order(), result.Paths.Order());
        Assert.Equal(5, result.TotalBytes);
        Assert.Equal(2, result.SkippedEntries);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            Task.Run(() => FolderImportDiscovery.Discover([source], library, new CancellationToken(true))));
    }
}
