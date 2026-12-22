using System.Threading.Channels;
using DriveMover.Application;
using DriveMover.Domain;

namespace DriveMover.Engines.Rclone;

internal static class SmallFilePipeline
{
    internal static async Task RunAsync(PlannedFile[] files, int chunkMiB, TransferTuning tuning,
        Func<PlannedFile, CancellationToken, Task<byte[]?>>? download,
        Func<PlannedFile, byte[]?, CancellationToken, Task> publish, CancellationToken token)
    {
        // At most N downloads + N queued + N held by consumers + N upload copies.
        // Large streams run separately and keep the existing single/double-buffer budget.
        var maximum = tuning.Status.MaximumParallel;
        var threshold = Math.Min(1048576L, chunkMiB * 1048576L / 4);
        bool Small(PlannedFile file) => download is not null && file.Length > 0 && file.Length <= threshold;
        async Task Upload(PlannedFile file, byte[]? data, CancellationToken ct)
        {
            await tuning.RunAsync(() => publish(file, data, ct), ct);
            tuning.Feedback(false);
        }

        // Avoid a serial barrier on each size change. Reorder only nearby pending files.
        if (download is not null)
        {
            const int window = 128;
            for (var offset = 0; offset < files.Length; offset += window)
            {
                token.ThrowIfCancellationRequested();
                var batch = new ArraySegment<PlannedFile>(files, offset, Math.Min(window, files.Length - offset));
                batch.OrderByDescending(Small).ToArray().CopyTo(files, offset);
            }
        }
        for (var start = 0; start < files.Length;)
        {
            token.ThrowIfCancellationRequested();
            var small = Small(files[start]);
            var end = start + 1;
            while (end < files.Length && Small(files[end]) == small) end++;
            var group = new ArraySegment<PlannedFile>(files, start, end - start);
            start = end;
            if (!small || group.Count < 2)
            {
                await Parallel.ForEachAsync(group, new ParallelOptions { MaxDegreeOfParallelism = tuning.Status.StreamLimit, CancellationToken = token },
                    async (file, ct) => await Upload(file, null, ct));
                continue;
            }

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var options = new ParallelOptions { MaxDegreeOfParallelism = maximum, CancellationToken = stop.Token };
            var ready = Channel.CreateBounded<(PlannedFile File, byte[]? Data)>(maximum);
            async Task Produce()
            {
                try
                {
                    await Parallel.ForEachAsync(group, options, async (file, ct) =>
                    {
                        byte[]? data = null;
                        await tuning.RunAsync(async () => { data = await download!(file, ct); }, ct);
                        await ready.Writer.WriteAsync((file, data), ct);
                    });
                }
                catch { await stop.CancelAsync(); throw; }
                finally { ready.Writer.TryComplete(); }
            }

            async Task Consume()
            {
                try
                {
                    await Parallel.ForEachAsync(ready.Reader.ReadAllAsync(stop.Token), options,
                        async (item, ct) => await Upload(item.File, item.Data, ct));
                }
                catch { await stop.CancelAsync(); throw; }
            }

            await Task.WhenAll(Produce(), Consume());
        }
    }
}
