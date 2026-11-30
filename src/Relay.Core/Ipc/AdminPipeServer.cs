using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Logging;

namespace Relay.Core.Ipc;

public interface IAdminRequestHandler
{
    Task<AdminResponse> HandleAsync(AdminRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Named pipe server for the admin tool. On Windows the pipe is restricted to local Administrators,
/// SYSTEM and the service account; access over the network is explicitly denied.
/// </summary>
public sealed class AdminPipeServer
{
    private const int MaxInstances = 4;

    private readonly IAdminRequestHandler _handler;
    private readonly ILogger<AdminPipeServer> _logger;
    private readonly string _pipeName;

    public AdminPipeServer(IAdminRequestHandler handler, ILogger<AdminPipeServer> logger, string pipeName = PipeFraming.PipeName)
    {
        _handler = handler;
        _logger = logger;
        _pipeName = pipeName;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var clients = new List<Task>();
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreatePipe();
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                var connected = pipe;
                pipe = null;
                clients.RemoveAll(t => t.IsCompleted);
                clients.Add(Task.Run(() => HandleClientAsync(connected, cancellationToken), CancellationToken.None));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (IOException ex)
            {
                // All instances busy or pipe broken; back off briefly.
                _logger.LogDebug(ex, "Beheer-pipe: wachten op vrije instantie");
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Beheer-pipe: fout bij accepteren van verbinding");
                await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                pipe?.Dispose();
            }
        }

        await Task.WhenAll(clients).ConfigureAwait(false);
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        await using (pipe)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                var request = await PipeFraming.ReadAsync<AdminRequest>(pipe, timeout.Token).ConfigureAwait(false);
                AdminResponse response;
                if (request is null)
                {
                    response = new AdminResponse { Error = "Leeg verzoek." };
                }
                else
                {
                    try
                    {
                        response = await _handler.HandleAsync(request, timeout.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogError(ex, "Beheer-pipe: opdracht {Command} mislukt", request.Command);
                        response = new AdminResponse { Error = ex.Message };
                    }
                }

                await PipeFraming.WriteAsync(pipe, response, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or EndOfStreamException or InvalidDataException)
            {
                _logger.LogDebug(ex, "Beheer-pipe: verbinding afgebroken");
            }
        }
    }

    private NamedPipeServerStream CreatePipe()
    {
        if (OperatingSystem.IsWindows())
        {
            return CreateSecuredPipe();
        }

        return new NamedPipeServerStream(_pipeName, PipeDirection.InOut, MaxInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    }

    [SupportedOSPlatform("windows")]
    private NamedPipeServerStream CreateSecuredPipe()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        var self = WindowsIdentity.GetCurrent().User;
        if (self is not null)
        {
            security.AddAccessRule(new PipeAccessRule(self, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        return NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.InOut, MaxInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, security);
    }
}
