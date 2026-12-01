using TagEverything.Core.Services;

namespace TagEverything.Tests;

public class ImportQueueResultsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LookaheadOverlapsConfirmationInOrderAndDrainsCanceledWork(bool cancel)
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var paths = new[] { "first", "second", "third" }.Select(n => Path.Combine(library.Root, "TagEverythingData", n + ".txt")).ToArray();
        foreach (var path in paths) await File.WriteAllTextAsync(path, path);
        var media = new LookaheadMedia(paths[1]);
        var queue = new ImportQueueService(new(new(), media));
        using var cancellation = new CancellationTokenSource();
        var confirmed = new List<string>();
        var result = await queue.RunAsync(paths, false, async (context, _) =>
        {
            confirmed.Add(context.FilePath);
            if (context.FilePath != paths[0]) return;
            await media.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.DoesNotContain(paths[2], media.Paths);
            if (cancel) cancellation.Cancel();
            else media.Resume.TrySetResult();
        }, token: cancellation.Token);
        Assert.Equal(cancel, result.IsCanceled);
        Assert.Equal(cancel ? 1 : 3, result.Completed);
        Assert.Equal(cancel ? 2 : 0, result.CanceledCount);
        Assert.Equal(paths, result.Items.Select(i => i.Path));
        Assert.Equal(cancel ? paths.Take(1) : paths, confirmed);
        Assert.Equal(0, media.Active);
        Assert.Equal(1, media.MaximumActive);
        media.Resume.TrySetResult();
        Assert.Equal(1, (await queue.RunAsync([paths[1]], false, (_, _) => Task.CompletedTask)).Completed);
    }

    [Fact]
    public async Task CancellationReturnsFailuresSuccessesSkipsAndUnprocessedFiles()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var paths = new[] { "missing", "imported", "skipped", "canceled", "not-reached" }.Select(n => Path.Combine(library.Root, "TagEverythingData", n + ".txt")).ToArray();
        foreach (var path in paths.Skip(1).Take(3)) await File.WriteAllTextAsync(path, path);
        using var cancellation = new CancellationTokenSource();
        var queue = new ImportQueueService(new(new(), new()));
        var result = await queue.RunWithDecisionsAsync(paths, true, (context, token) =>
        {
            if (context.FilePath == paths[3]) { cancellation.Cancel(); token.ThrowIfCancellationRequested(); }
            return Task.FromResult(context.FilePath == paths[2] ? ImportOutcome.Skipped : ImportOutcome.Imported);
        }, token: cancellation.Token);
        Assert.True(result.IsCanceled); Assert.Equal(1, result.Completed); Assert.Equal(1, result.Skipped); Assert.Equal(2, result.CanceledCount);
        Assert.Equal(paths[0], Assert.Single(result.Failures).Path); Assert.True(result.Failures[0].RegisterInPlace);
        Assert.Equal(paths, result.Items.Select(i => i.Path));
        Assert.Equal(new[] { ImportOutcome.Failed, ImportOutcome.Imported, ImportOutcome.Skipped, ImportOutcome.Canceled, ImportOutcome.Canceled }, result.Items.Select(i => i.Outcome));
        await File.WriteAllTextAsync(paths[0], "now available");
        var retry = await queue.RunAsync(result.Failures.Select(f => f.Path), true, (_, _) => Task.CompletedTask);
        Assert.False(retry.IsCanceled); Assert.Equal(1, retry.Completed); Assert.Empty(retry.Failures);
    }

    [Fact]
    public async Task CancellationWhileWaitingDoesNotReleaseAnotherRunsQueueGate()
    {
        await using var library = new TestLibrary(); await library.InitializeAsync();
        var source = await library.SourceAsync();
        var queue = new ImportQueueService(new(new(), new()));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = queue.RunAsync([source.FilePath], false, async (_, _) => { entered.SetResult(); await finish.Task; });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource();
        var waiting = queue.RunAsync([source.FilePath], false, (_, _) => Task.CompletedTask, token: cancellation.Token);
        cancellation.Cancel();
        var canceled = await waiting;
        Assert.True(canceled.IsCanceled); Assert.Equal(0, canceled.Completed); Assert.Equal(1, canceled.CanceledCount);
        var third = queue.RunAsync([source.FilePath], false, (_, _) => Task.CompletedTask);
        Assert.False(third.IsCompleted);
        finish.SetResult();
        Assert.Equal(1, (await first).Completed); Assert.Equal(1, (await third).Completed);
    }

    private sealed class LookaheadMedia(string blockedPath) : MetadataExtractionService
    {
        public System.Collections.Concurrent.ConcurrentBag<string> Paths { get; } = [];
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Active;
        public int MaximumActive;
        public override async Task<MediaMetadata> ExtractMetadataWithProbeAsync(string path, bool isVideo, CancellationToken token = default)
        {
            var active = Interlocked.Increment(ref Active);
            MaximumActive = Math.Max(MaximumActive, active);
            Paths.Add(path);
            try
            {
                if (path == blockedPath) { Entered.TrySetResult(); await Resume.Task.WaitAsync(token); }
                return await base.ExtractMetadataWithProbeAsync(path, isVideo, token);
            }
            finally { Interlocked.Decrement(ref Active); }
        }
    }
}
