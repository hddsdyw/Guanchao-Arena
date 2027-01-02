using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading.Channels;

namespace Guanchao.Events;

// One local topic, many subscribers. No commands on this pipe. Writers never
// wait for a spectator: a slow reader must reconnect and reconcile a snapshot.
internal sealed class ProgressPublisher : IDisposable
{
    readonly string name;
    readonly CancellationTokenSource lifetime = new();
    readonly ConcurrentDictionary<NamedPipeServerStream,Channel<string>> clients = new();
    readonly Task listener;
    readonly ConcurrentDictionary<NamedPipeServerStream,TaskCompletionSource> writers = new();
    int closed, finishing;
    string? opening;

    readonly Action<PipeStream>? checkPeer;
    internal ProgressPublisher(string topic,Action<PipeStream>? validate=null)
    {
        checkPeer=validate;
        name = topic;
        var first = Open(true);
        listener = Accept(first);
    }

    NamedPipeServerStream Open(bool first) => new(name, PipeDirection.InOut,
        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | (first ? PipeOptions.FirstPipeInstance : 0));

    async Task Accept(NamedPipeServerStream pipe)
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                await pipe.WaitForConnectionAsync(lifetime.Token).ConfigureAwait(false);
                var connected = pipe;
                try { pipe = Open(false); }
                catch { connected.Dispose(); throw; }
                if (clients.Count >= 32 || Volatile.Read(ref closed)!=0) { connected.Dispose(); continue; }
                try {checkPeer?.Invoke(connected);}
                catch(Exception e) when(e is not OutOfMemoryException) {connected.Dispose();continue;}
                var queue = Channel.CreateBounded<string>(64);
                writers[connected] = new(TaskCreationOptions.RunContinuationsAsynchronously);
                clients[connected] = queue;
                if(Volatile.Read(ref finishing)!=0 || Volatile.Read(ref closed)!=0)queue.Writer.TryComplete();
                _ = Send(connected, queue);
            }
        }
        catch (Exception e) when(e is IOException or ObjectDisposedException or OperationCanceledException or UnauthorizedAccessException) { }
        finally { pipe.Dispose(); }
    }

    async Task Send(NamedPipeServerStream pipe,Channel<string> queue)
    {
        try
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            // Reading one byte also detects clients that leave while the source is idle.
            var departure = pipe.ReadAsync(new byte[1].AsMemory(), cancel.Token).AsTask();
            _ = departure.ContinueWith(t => {
                _ = t.Exception;
                queue.Writer.TryComplete();
            }, TaskScheduler.Default);
            await pipe.WriteAsync("E1|ready\n"u8.ToArray(),cancel.Token).ConfigureAwait(false);
            string? first=Volatile.Read(ref opening);
            if(first!=null)await pipe.WriteAsync(Encoding.ASCII.GetBytes(first+"\n"),cancel.Token).ConfigureAwait(false);
            await foreach(var item in queue.Reader.ReadAllAsync(cancel.Token).ConfigureAwait(false))
            {
                if (departure.IsCompleted) break;
                if(item==first) continue;
                cancel.CancelAfter(2000);
                await pipe.WriteAsync(Encoding.ASCII.GetBytes(item+"\n"),cancel.Token).ConfigureAwait(false);
                cancel.CancelAfter(Timeout.Infinite);
            }
        }
        catch(Exception e) when(e is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException) { }
        finally {
            clients.TryRemove(pipe,out _); pipe.Dispose();
            if(writers.TryRemove(pipe,out var sender))sender.TrySetResult();
        }
    }

    public void Publish(string item, bool initial = false)
    {
        if(item.Length > 240 || item.Contains('\n') || item.Contains('\r')) throw new ArgumentException(nameof(item));
        Volatile.Write(ref opening,initial?item:null);
        foreach(var q in clients.Values)
            if(!q.Writer.TryWrite(item)) q.Writer.TryComplete();
    }

    // Flush queued end-of-match events without stalling the match/UI thread.
    internal void Finish()
    {
        if(Interlocked.Exchange(ref finishing,1)!=0)return;
        var pending=clients.ToArray();
        foreach(var c in pending)c.Value.Writer.TryComplete();
        if(pending.Length==0) {Dispose();return;}
        _=Drain();
        async Task Drain()
        {
            try {
                // Reader.Completion can precede the final pipe write. Wait for Send's
                // disposal instead, bounded independently of a stalled subscriber.
                await Task.WhenAll(writers.Values.Select(t=>t.Task)).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            } catch(TimeoutException) { }
            finally { Dispose(); }
        }
    }

    public void Dispose()
    {
        if(Interlocked.Exchange(ref closed,1)!=0)return;
        lifetime.Cancel();
        foreach(var pair in clients) {pair.Value.Writer.TryComplete(); pair.Key.Dispose();}
        _=listener.ContinueWith(_=>lifetime.Dispose(),TaskScheduler.Default);
    }
}
