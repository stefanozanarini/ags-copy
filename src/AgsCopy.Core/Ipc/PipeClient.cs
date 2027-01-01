using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace AgsCopy.Core.Ipc;

public sealed class ServiceException(string message) : Exception(message);

public static class PipeClient
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Sends one request to the service.</summary>
    /// <exception cref="ServiceUnavailableException">The service is not running.</exception>
    /// <exception cref="ServiceException">The service refused or failed the request.</exception>
    public static async Task<T?> CallAsync<T>(string command, object? payload = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? DefaultTimeout);

        // Identification lets the service check whether the caller is an administrator.
        await using var pipe = new NamedPipeClientStream(".", Pipe.Name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            await pipe.ConnectAsync(3000, cts.Token);
        }
        catch (TimeoutException)
        {
            throw new ServiceUnavailableException();
        }
        // Passwords and keys go out on this connection: only to the service itself.
        CheckServer(pipe);

        var request = new PipeRequest
        {
            Command = command,
            Lang = Loc.Language,
            Payload = payload is null ? null : JsonSerializer.SerializeToElement(payload, Json.Options),
        };

        var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync(JsonSerializer.Serialize(request, Json.Options).AsMemory(), cts.Token);

        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 65536, leaveOpen: true);
        var line = await reader.ReadLineAsync(cts.Token) ?? throw new ServiceException("The service closed the connection.");
        var response = JsonSerializer.Deserialize<PipeResponse>(line, Json.Options) ?? throw new ServiceException("Invalid response.");
        if (!response.Ok) throw new ServiceException(response.Error ?? "Error");
        return response.Payload is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } p
            ? p.Deserialize<T>(Json.Options)
            : default;
    }

    public static Task CallAsync(string command, object? payload = null, TimeSpan? timeout = null, CancellationToken ct = default) =>
        CallAsync<JsonElement?>(command, payload, timeout, ct);

    /// <summary>
    /// While the service is stopped (an upgrade, a restart) any program may create a pipe with its name and wait
    /// for the GUI or agscopy to send it what they send the service. The process at the other end must be the
    /// AGS-Copy service (or, in the portable exe, this very process).
    /// </summary>
    private static void CheckServer(NamedPipeClientStream pipe)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server))
            throw new ServiceUnavailableException();
        var expected = AppPaths.Portable ? (uint)Environment.ProcessId : ServiceProcessId(AppPaths.ServiceName);
        if (expected == 0 || server != expected)
            throw new ServiceException(Loc.T("err.pipe.server"));
    }

    /// <summary>The process id of a running service, 0 when it is not running or cannot be asked.</summary>
    private static uint ServiceProcessId(string name)
    {
        var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager == IntPtr.Zero) return 0;
        try
        {
            var service = OpenServiceW(manager, name, ServiceQueryStatus);
            if (service == IntPtr.Zero) return 0;
            try
            {
                var status = new byte[36]; // SERVICE_STATUS_PROCESS
                if (!QueryServiceStatusEx(service, 0, status, status.Length, out _)) return 0;
                return BitConverter.ToUInt32(status, 28); // dwProcessId
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr manager, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr service, int level, byte[] buffer, int size, out int needed);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}

public sealed class ServiceUnavailableException() : Exception("The AGS-Copy service is not running.");
