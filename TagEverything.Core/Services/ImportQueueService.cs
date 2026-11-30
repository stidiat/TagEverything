using TagEverything.Core.Models;

namespace TagEverything.Core.Services;

public sealed record ImportQueueProgress(int Index, int Total, string FileName, string Stage, double Percent);
public sealed record ImportQueueFailure(string Path, string Error, bool RegisterInPlace,
    IReadOnlyList<string>? Tags = null, bool ReviewEach = true);
public enum ImportOutcome { Imported, Skipped, Failed, Canceled }
public sealed record ImportQueueItemResult(string Path, ImportOutcome Outcome);
public sealed record ImportQueueResult(IReadOnlyList<ImportQueueFailure> Failures, int Completed, int Skipped = 0, bool IsCanceled = false)
{
    public IReadOnlyList<ImportQueueItemResult> Items { get; init; } = [];
    public int CanceledCount => Items.Count(i => i.Outcome == ImportOutcome.Canceled);
}

public sealed class ImportQueueService(ImportAnalysisService analysis)
{
    private readonly SemaphoreSlim _queue = new(1, 1);
    public Task<ImportQueueResult> RunAsync(IEnumerable<string> paths, bool registerInPlace,
        Func<FileImportContext, CancellationToken, Task> confirm,
        IProgress<ImportQueueProgress>? progress = null, CancellationToken token = default)
        => RunWithDecisionsAsync(paths, registerInPlace, async (context, cancellation) =>
        {
            await confirm(context, cancellation);
            return ImportOutcome.Imported;
        }, progress, token);

    public async Task<ImportQueueResult> RunWithDecisionsAsync(IEnumerable<string> paths, bool registerInPlace,
        Func<FileImportContext, CancellationToken, Task<ImportOutcome>> confirm,
        IProgress<ImportQueueProgress>? progress = null, CancellationToken token = default)
    {
        var files = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var failures = new List<ImportQueueFailure>();
        var outcomes = new List<ImportQueueItemResult>();
        var completed = 0;
        var skipped = 0;
        var current = 0;
        var acquired = false;
        try
        {
            await _queue.WaitAsync(token);
            acquired = true;
            for (; current < files.Count; current++)
            {
                token.ThrowIfCancellationRequested();
                var index = current + 1;
                var path = files[current];
                var itemProgress = new InlineProgress<OperationProgress>(p => progress?.Report(new(index, files.Count, Path.GetFileName(path), p.Stage, p.Percent)));
                try
                {
                    var context = await analysis.AnalyzeAsync(path, itemProgress, token);
                    context.RegisterInPlace = registerInPlace;
                    var outcome = await confirm(context, token);
                    if (outcome == ImportOutcome.Imported) completed++;
                    else if (outcome == ImportOutcome.Skipped) skipped++;
                    else throw new InvalidOperationException("导入确认必须返回成功或跳过。");
                    outcomes.Add(new(path, outcome));
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    failures.Add(new(path, ex.Message, registerInPlace));
                    outcomes.Add(new(path, ImportOutcome.Failed));
                }
            }
            return new(failures, completed, skipped) { Items = outcomes };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            outcomes.AddRange(files.Skip(current).Select(path => new ImportQueueItemResult(path, ImportOutcome.Canceled)));
            return new(failures, completed, skipped, true) { Items = outcomes };
        }
        finally { if (acquired) _queue.Release(); }
    }
}

public sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
