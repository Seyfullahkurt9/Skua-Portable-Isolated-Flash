using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Skua.WPF.Flash;

/// <summary>
/// Client side of the out-of-process Flash bridge. Starts
/// <c>Skua.FlashHost.exe</c>, connects to its named pipe and forwards
/// <c>CallFunction</c> requests. Flash callbacks are raised through
/// <see cref="FlashCall"/>.
/// </summary>
internal sealed class RemoteFlashSession : IDisposable
{
    private readonly Process _process;
    private readonly NamedPipeClientStream _pipe;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<PipeReply>> _pending = new();
    private readonly object _writeLock = new();
    private readonly TaskCompletionSource<IntPtr> _ready =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _nextId;
    private volatile bool _disposed;
    private IntPtr _job;

    private static readonly bool DebugEnabled =
        string.Equals(Environment.GetEnvironmentVariable("SKUA_FLASH_HOST_DEBUG"), "1", StringComparison.Ordinal);

    public IntPtr HostWindowHandle { get; private set; }

    /// <summary>Summary of which containment measures were applied.</summary>
    public string HardeningStatus { get; private set; } = string.Empty;

    public event Action<string>? FlashCall;
    public event Action? HostExited;

    private RemoteFlashSession(
        Process process,
        NamedPipeClientStream pipe,
        StreamReader reader,
        StreamWriter writer)
    {
        _process = process;
        _pipe = pipe;
        _reader = reader;
        _writer = writer;
    }

    public static RemoteFlashSession Start(string hostExePath, string swfPath, TimeSpan timeout)
    {
        if (!File.Exists(hostExePath))
            throw new FileNotFoundException(
                "Skua.FlashHost.exe was not found next to Skua.exe. " +
                "Publish the portable package (Publish-Portable.ps1) or build Skua.FlashHost.",
                hostExePath);

        string pipeName = "skua-flash-" + Guid.NewGuid().ToString("N");

        ProcessStartInfo startInfo = new(hostExePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(hostExePath) ?? AppContext.BaseDirectory
        };
        startInfo.ArgumentList.Add("--pipe");
        startInfo.ArgumentList.Add(pipeName);
        startInfo.ArgumentList.Add("--swf");
        startInfo.ArgumentList.Add(swfPath);

        Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start Skua.FlashHost.exe.");

        NamedPipeClientStream pipe = new(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);

        try
        {
            pipe.Connect((int)timeout.TotalMilliseconds);
        }
        catch
        {
            try { process.Kill(true); } catch { /* ignored */ }
            pipe.Dispose();
            process.Dispose();
            throw;
        }

        StreamReader reader = new(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        StreamWriter writer = new(pipe, new UTF8Encoding(false), 4096, leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n"
        };

        RemoteFlashSession session = new(process, pipe, reader, writer);
        _ = Task.Run(session.ReadLoopAsync);

        // Harden the host before it is allowed to create the Flash control.
        // The host waits for the "go" command before touching Flash, so this is
        // race-free: Flash is only ever instantiated with the reduced token.
        //
        // Escape hatches (documented in PORTABLE.md):
        //   SKUA_FLASH_HOST_INTEGRITY=medium  keep the user's integrity level
        //   SKUA_FLASH_HOST_JOB=0             skip the kill-on-close job object
        string integrityMode =
            Environment.GetEnvironmentVariable("SKUA_FLASH_HOST_INTEGRITY") ?? "low";
        bool wantLowIntegrity =
            !integrityMode.Equals("medium", StringComparison.OrdinalIgnoreCase) &&
            !integrityMode.Equals("off", StringComparison.OrdinalIgnoreCase);

        bool wantJob = !string.Equals(
            Environment.GetEnvironmentVariable("SKUA_FLASH_HOST_JOB"),
            "0",
            StringComparison.Ordinal);

        session._job = wantJob ? ProcessHardening.TryCreateKillOnCloseJob(process) : IntPtr.Zero;
        bool lowIntegrity = wantLowIntegrity && ProcessHardening.TryLowerToLowIntegrity(process);

        session.HardeningStatus =
            $"job={(session._job != IntPtr.Zero ? "on" : "off")}, " +
            $"lowIntegrity={(lowIntegrity ? "on" : "off")}";

        try
        {
            session.SendRaw(new { id = 0, cmd = "go" });
        }
        catch
        {
            session.Dispose();
            throw;
        }

        if (!session._ready.Task.Wait(timeout))
        {
            session.Dispose();
            throw new TimeoutException("The isolated Flash host did not become ready in time.");
        }

        session.HostWindowHandle = session._ready.Task.Result;
        return session;
    }

    /// <summary>
    /// Asks the host to put keyboard focus on the ActiveX control. The host owns
    /// the control, so it is the only process that can focus the real Flash
    /// window (the outer host window is reparented into Skua).
    /// </summary>
    public void RequestFocus()
    {
        if (_disposed)
            return;

        try
        {
            SendRaw(new { id = 0, cmd = "focus" });
        }
        catch
        {
            // The host is gone; the regular disconnect path will report it.
        }
    }

    public string? CallFunction(string xml, TimeSpan? timeout = null)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(RemoteFlashSession));

        int id = Interlocked.Increment(ref _nextId);
        TaskCompletionSource<PipeReply> completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;

        try
        {
            SendRaw(new { id, cmd = "call", xml });
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }

        if (!completion.Task.Wait(timeout ?? TimeSpan.FromSeconds(30)))
        {
            _pending.TryRemove(id, out _);
            throw new TimeoutException($"Flash host did not answer call #{id} in time.");
        }

        PipeReply reply = completion.Task.Result;
        if (!reply.Ok)
            throw new InvalidOperationException(reply.Error ?? "Flash host reported an error.");
        return reply.Result;
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            string? line;
            while ((line = await _reader.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(line);
                    JsonElement root = doc.RootElement;

                    if (root.TryGetProperty("type", out JsonElement typeElement) &&
                        typeElement.GetString() == "event")
                    {
                        HandleEvent(root);
                        continue;
                    }

                    if (!root.TryGetProperty("id", out JsonElement idElement) ||
                        !idElement.TryGetInt32(out int id))
                        continue;

                    bool ok = root.TryGetProperty("ok", out JsonElement okElement) &&
                              okElement.ValueKind == JsonValueKind.True;

                    string? result = root.TryGetProperty("result", out JsonElement resultElement) &&
                                     resultElement.ValueKind == JsonValueKind.String
                        ? resultElement.GetString()
                        : null;

                    string? error = root.TryGetProperty("error", out JsonElement errorElement) &&
                                    errorElement.ValueKind == JsonValueKind.String
                        ? errorElement.GetString()
                        : null;

                    if (_pending.TryRemove(id, out TaskCompletionSource<PipeReply>? completion))
                        completion.TrySetResult(new PipeReply(ok, result, error));
                }
                catch
                {
                    // Ignore malformed lines; keep the bridge alive.
                }
            }
        }
        catch
        {
            // Pipe closed.
        }
        finally
        {
            FailAllPending("The isolated Flash host disconnected.");

            if (!_disposed)
            {
                try { HostExited?.Invoke(); } catch { /* ignored */ }
            }
        }
    }

    private void HandleEvent(JsonElement root)
    {
        if (!root.TryGetProperty("event", out JsonElement eventElement))
            return;

        switch (eventElement.GetString())
        {
            case "ready":
                if (root.TryGetProperty("hwnd", out JsonElement hwndElement) &&
                    hwndElement.TryGetInt64(out long hwnd))
                {
                    HostWindowHandle = new IntPtr(hwnd);
                    _ready.TrySetResult(HostWindowHandle);
                }
                break;

            case "flashCall":
                if (root.TryGetProperty("request", out JsonElement requestElement))
                {
                    string request = requestElement.GetString() ?? string.Empty;
                    Log($"event=flashCall len={request.Length}");
                    try { FlashCall?.Invoke(request); } catch { /* ignored */ }
                }
                break;

            case "error":
                if (root.TryGetProperty("message", out JsonElement messageElement))
                {
                    try
                    {
                        File.AppendAllText(
                            Path.Combine(Path.GetTempPath(), "skua-flashhost.log"),
                            $"{DateTime.Now:O} host error: {messageElement.GetString()}{Environment.NewLine}");
                    }
                    catch { /* ignored */ }
                }
                break;
        }
    }

    private static void Log(string message)
    {
        if (!DebugEnabled)
            return;

        try
        {
            File.AppendAllText(
                Path.Combine(Path.GetTempPath(), "skua-flashhost.log"),
                $"{DateTime.Now:O} client: {message}{Environment.NewLine}");
        }
        catch { /* ignored */ }
    }

    private void SendRaw(object payload)
    {
        string json = JsonSerializer.Serialize(payload);
        lock (_writeLock)
        {
            _writer.WriteLine(json);
            _writer.Flush();
        }
    }

    private void FailAllPending(string reason)
    {
        foreach (int id in _pending.Keys)
        {
            if (_pending.TryRemove(id, out TaskCompletionSource<PipeReply>? completion))
                completion.TrySetException(new IOException(reason));
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try { SendRaw(new { id = 0, cmd = "shutdown" }); } catch { /* ignored */ }
        try { _pipe.Dispose(); } catch { /* ignored */ }

        try
        {
            if (!_process.HasExited && !_process.WaitForExit(2000))
                _process.Kill(true);
        }
        catch { /* ignored */ }

        // Closing the job with KILL_ON_JOB_CLOSE also reaps anything the host
        // might have spawned, even if it escaped the normal shutdown path.
        ProcessHardening.CloseJob(_job);
        _job = IntPtr.Zero;

        try { _process.Dispose(); } catch { /* ignored */ }
    }

    private sealed record PipeReply(bool Ok, string? Result, string? Error);
}
