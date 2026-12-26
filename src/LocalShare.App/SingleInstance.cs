using System.IO.Pipes;

namespace LocalShare.App;

/// <summary>Druga kopija istog profila samo pokaže prozor prve i ugasi se.</summary>
internal sealed class SingleInstance : IDisposable
{
    public static event Action? ShowRequested;

    private readonly FileStream _lock;
    private readonly CancellationTokenSource _stop = new();

    private SingleInstance(FileStream file, string pipe)
    {
        _lock = file;
        _ = ListenAsync(pipe);
    }

    public static SingleInstance? TryAcquire(string name, bool showOther)
    {
        var pipe = name + "-" + Environment.UserName;
        try
        {
            return new SingleInstance(new FileStream(Path.Combine(Program.DataDir, "radi.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None), pipe);
        }
        catch (IOException)
        {
            if (!showOther) return null;
            try
            {
                using var client = new NamedPipeClientStream(".", pipe, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                client.Connect(2000);
            }
            catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { }
            return null;
        }
    }

    private async Task ListenAsync(string pipe)
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(pipe, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                ShowRequested?.Invoke();
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(1000).ConfigureAwait(false); }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _lock.Dispose();
    }
}
