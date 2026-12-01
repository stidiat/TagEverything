using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Services;

namespace TagEverything.Tests;

public class PreviewGalleryTests
{
    [Fact]
    public void GalleryRoundTripsOrderedImagesAndRejectsCorruptLengths()
    {
        var data = PreviewImagePack.Encode([new(new byte[] { 1, 2, 3 }, 2), new(new byte[] { 4, 5 }, 4)])!;
        var images = PreviewImagePack.Decode(data);
        Assert.Equal(2, images.Count);
        Assert.Equal(new byte[] { 1, 2, 3 }, images[0].Data.ToArray());
        Assert.Equal(new byte[] { 4, 5 }, images[1].Data.ToArray());
        Assert.Equal(2, images[0].TimeSeconds); Assert.Equal(4, images[1].TimeSeconds);
        Assert.Empty(PreviewImagePack.Decode(null));
        Assert.Null(PreviewImagePack.Encode([]));
        Assert.Throws<InvalidDataException>(() => PreviewImagePack.Decode(data[..^1]));
        Assert.Throws<InvalidDataException>(() => PreviewImagePack.Decode([.. data, 0]));
        var forged = (byte[])data.Clone(); BitConverter.GetBytes(int.MaxValue).CopyTo(forged, 4);
        Assert.Throws<InvalidDataException>(() => PreviewImagePack.Decode(forged));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task PreviewCountMustBePositive(int count)
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => new MetadataExtractionService()
            .ExtractPreviewAsync("unused", ".txt", videoPreviewImageCount: count));
    }

    [Fact]
    public async Task GallerySurvivesRecycleAndBackupAndIsExcludedFromCatalogPages()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var context = await library.SourceAsync("gallery content");
        context.Thumbnail = [10, 20];
        context.PreviewImagesData = PreviewImagePack.Encode([new(new byte[] { 1, 2 }, 2), new(new byte[] { 3, 4 }, 4)]);
        var record = await library.Operations.ImportAsync(library.Root, context, ["keep"]);
        await using (var db = library.Open())
        {
            var page = await new FileCatalogService().LoadPageAsync(db, null, [], 1);
            Assert.Null(Assert.Single(page.Files).PreviewImagesData);
        }
        await library.Operations.DeleteAsync(library.Root, [record]);
        var batch = Assert.Single(await library.Operations.ListDeletedAsync(library.Root));
        await library.Operations.RestoreDeletedAsync(library.Root, batch.Id);
        await using (var db = library.Open()) Assert.Equal(context.PreviewImagesData, (await db.Files.SingleAsync()).PreviewImagesData);
        var backup = Path.Combine(library.Root, "gallery.tagbackup");
        var backups = new LibraryBackupService(); await backups.CreateAsync(library.Root, backup);
        await using (var db = library.Open()) await db.Files.ExecuteUpdateAsync(s => s.SetProperty(f => f.PreviewImagesData, (byte[]?)null));
        await backups.RestoreAsync(library.Root, backup);
        await using var restored = library.Open();
        var file = await restored.Files.Include(f => f.Tags).SingleAsync();
        Assert.Equal(context.PreviewImagesData, file.PreviewImagesData);
        Assert.Equal(2, PreviewImagePack.Decode(file.PreviewImagesData).Count);
        Assert.Equal("keep", Assert.Single(file.Tags).Name);
    }
}
