namespace Ghpmv.Core.Snapshot;

internal static class AtomicFile
{
    internal static async Task WriteAsync(
        string path, bool overwrite, Func<Stream, Task> write, CancellationToken cancellationToken)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            await using (stream.ConfigureAwait(false))
            {
                await write(stream).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite);
        }
        catch (Exception failure)
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"{failure.Message} Could not remove '{temporary}': {cleanup.Message}",
                    new AggregateException(failure, cleanup));
            }

            throw;
        }
    }
}
