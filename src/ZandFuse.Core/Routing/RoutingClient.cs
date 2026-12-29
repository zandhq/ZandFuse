using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace ZandFuse.Core.Routing;

/// <summary>Talks to the background service. One JSON line per request, one per reply.</summary>
public sealed class RoutingClient : IDisposable
{
    private readonly SemaphoreSlim _one = new(1, 1);
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;

    public async Task<PipeReply?> SendAsync(PipeRequest request, CancellationToken ct = default)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(4000);
            if (_pipe is null)
            {
                // Identification only: the service may learn who we are, never act as us.
                var pipe = new NamedPipeClientStream(".", Json.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                try { await pipe.ConnectAsync(400, timeout.Token).ConfigureAwait(false); }
                catch { pipe.Dispose(); throw; }
                _pipe = pipe;
                _reader = new StreamReader(pipe, new UTF8Encoding(false), false, 8192, leaveOpen: true);
            }
            byte[] line = [.. JsonSerializer.SerializeToUtf8Bytes(request, Json.Options), (byte)'\n'];
            await _pipe.WriteAsync(line, timeout.Token).ConfigureAwait(false);
            string? answer = await _reader!.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            if (answer is null) { Drop(); return null; }
            return JsonSerializer.Deserialize<PipeReply>(answer, Json.Options);
        }
        catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException or JsonException)
        {
            Drop();
            ct.ThrowIfCancellationRequested();
            return null;
        }
        finally { _one.Release(); }
    }

    private void Drop() { _reader?.Dispose(); _pipe?.Dispose(); _reader = null; _pipe = null; }

    public void Dispose() => Drop();
}
