using System.IO.Pipes;

namespace Relay.Core.Ipc;

/// <summary>Client used by the admin tool to talk to the service.</summary>
public sealed class AdminPipeClient
{
    private readonly string _pipeName;

    public AdminPipeClient(string pipeName = PipeFraming.PipeName)
    {
        _pipeName = pipeName;
    }

    public async Task<AdminResponse> SendAsync(string command, object? payload = null, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));
        try
        {
            await using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(cts.Token).ConfigureAwait(false);
            var request = new AdminRequest
            {
                Command = command,
                Payload = payload is null ? null : PipeFraming.ToElement(payload),
            };
            await PipeFraming.WriteAsync(pipe, request, cts.Token).ConfigureAwait(false);
            return await PipeFraming.ReadAsync<AdminResponse>(pipe, cts.Token).ConfigureAwait(false)
                   ?? new AdminResponse { Error = "Geen antwoord van de service." };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AdminResponse { Error = "De service reageert niet (time-out). Controleer of de service draait." };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            return new AdminResponse { Error = "Geen verbinding met de service: " + ex.Message };
        }
    }

    public async Task<T?> SendAsync<T>(string command, object? payload = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(command, payload, timeout, cancellationToken).ConfigureAwait(false);
        if (!response.Success)
        {
            throw new AdminCommandException(response.Error ?? "Onbekende fout.");
        }

        return PipeFraming.FromElement<T>(response.Payload);
    }
}

public sealed class AdminCommandException : Exception
{
    public AdminCommandException(string message)
        : base(message)
    {
    }
}
