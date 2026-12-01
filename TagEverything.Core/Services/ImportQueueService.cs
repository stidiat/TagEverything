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
        var activePosition = -1;
        using var analysisStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<FileImportContext>? prepared = null;

        Task<FileImportContext> StartAnalysis(int position) => Task.Run(() =>
        {
            var path = files[position];
            var itemProgress = new InlineProgress<OperationProgress>(p =>
            {
                // Lookahead work must not replace the current file's confirmation/copy progress.
                if (Volatile.Read(ref activePosition) == position)
                    progress?.Report(new(position + 1, files.Count, Path.GetFileName(path), p.Stage, p.Percent));
            });
            return analysis.AnalyzeAsync(path, itemProgress, analysisStop.Token);
        }, analysisStop.Token);

        try
        {
            await _queue.WaitAsync(token);
            acquired = true;
            for (; current < files.Count; current++)
            {
                token.ThrowIfCancellationRequested();
                var index = current + 1;
                var path = files[current];
                Volatile.Write(ref activePosition, current);
                progress?.Report(new(index, files.Count, Path.GetFileName(path), "准备解析", 0));
                try
                {
                    var pending = prepared ?? StartAnalysis(current);
                    prepared = null;
                    var context = await pending;
                    context.RegisterInPlace = registerInPlace;
                    Volatile.Write(ref activePosition, -1);
                    progress?.Report(new(index, files.Count, Path.GetFileName(path), "等待确认", 100));
                    // Retain at most one next-file context. Confirmation and database writes
                    // stay in input order, including failures and duplicate decisions.
                    if (current + 1 < files.Count) prepared = StartAnalysis(current + 1);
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
        finally
        {
            Volatile.Write(ref activePosition, -1);
            analysisStop.Cancel();
            if (prepared != null)
            {
                // Observe unused failures and drain canceled FFmpeg/hash work before the next run.
                try { await prepared; }
                catch (Exception) { }
            }
            if (acquired) _queue.Release();
        }
    }
}

public sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
