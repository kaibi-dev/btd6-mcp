using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;

namespace BloonsAgent;

// One length-prefixed UTF-8 JSON object in each direction. No network listener.
internal sealed class PipeHost : IDisposable
{
    private sealed record Work(JsonElement Request, TaskCompletionSource<object> Reply, long Deadline);
    private readonly ConcurrentQueue<Work> queue = new();
    private readonly CancellationTokenSource stop = new();
    private static readonly JsonSerializerOptions Options = new() {
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    public PipeHost()
    {
        for (int i = 0; i < 4; i++) _ = Task.Run(Serve);
    }

    private static async Task Read(Stream stream, Memory<byte> bytes, CancellationToken token)
    {
        while (bytes.Length > 0)
        {
            int count = await stream.ReadAsync(bytes, token);
            if (count == 0) throw new EndOfStreamException();
            bytes = bytes[count..];
        }
    }

    private async Task Serve()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream("BloonsAgent.v1", PipeDirection.InOut, 4,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stop.Token);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(10000);
                var ct = timeout.Token;
                var header = new byte[4];
                await Read(pipe, header, ct);
                int size = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (size is < 2 or > 65536) continue;
                var data = new byte[size];
                await Read(pipe, data, ct);
                byte[] result;
                try
                {
                    var request = JsonSerializer.Deserialize<JsonElement>(data);
                    var reply = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (queue.Count >= 16) throw new InvalidOperationException("Busy. Read state before retrying.");
                    queue.Enqueue(new(request, reply, Environment.TickCount64 + 4000));
                    var value = await reply.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    result = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, result = value }, Options);
                }
                catch (Exception ex)
                {
                    result = JsonSerializer.SerializeToUtf8Bytes(new { ok = false, error = ex.Message });
                }
                BinaryPrimitives.WriteInt32LittleEndian(header, result.Length);
                await pipe.WriteAsync(header, ct);
                await pipe.WriteAsync(result, ct);
                // Wait for client acknowledgement so Windows does not discard unread bytes.
                await Read(pipe, new byte[1], ct);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or UnauthorizedAccessException)
            {
                if (!stop.IsCancellationRequested) await Task.Delay(50);
            }
        }
    }

    public void Pump(Func<JsonElement, object> dispatch)
    {
        if (!queue.TryDequeue(out var job)) return;
        try
        {
            if (Environment.TickCount64 > job.Deadline) throw new TimeoutException("Expired before execution.");
            job.Reply.TrySetResult(dispatch(job.Request));
        }
        catch (Exception ex) { job.Reply.TrySetException(ex); }
    }

    public void Dispose() => stop.Cancel();
}
