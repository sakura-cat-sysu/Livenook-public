using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Livenook.Core.Abstractions;
using Livenook.Core.Auth;
using Livenook.Core.Favorites;
using Livenook.Core.Protocol;

namespace Livenook.Platform;

public sealed record PythonRuntimePaths(
    string RuntimeDirectory,
    string PythonExecutable,
    string AppDirectory
)
{
    public string ScriptPath(string fileName) => Path.GetFullPath(Path.Combine(AppDirectory, fileName));
}

/// <summary>
/// Locates the bundled embedded CPython 3.14 runtime by absolute path (never relies on PATH).
/// Explicit and environment overrides precede the deployed runtime and local development staging.
/// </summary>
public static class PythonRuntimeLocator
{
    public static PythonRuntimePaths? TryLocate(string? explicitRuntimeDir = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitRuntimeDir))
        {
            candidates.Add(explicitRuntimeDir);
        }

        var envOverride = Environment.GetEnvironmentVariable("LIVENOOK_PYTHON_RUNTIME");
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            candidates.Add(envOverride);
        }

        candidates.Add(Path.Combine(AppContext.BaseDirectory, "python"));

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var staged = Path.Combine(dir.FullName, "windows", "build", "staging", "python-runtime");
            if (Directory.Exists(staged))
            {
                candidates.Add(staged);
                break;
            }

            dir = dir.Parent;
        }

        foreach (var rawDir in candidates)
        {
            var fullDir = Path.GetFullPath(rawDir);
            var exe = Path.Combine(fullDir, "python.exe");
            var appDir = Path.Combine(fullDir, "app");
            if (
                File.Exists(exe)
                && File.Exists(Path.Combine(appDir, "bridge.py"))
                && File.Exists(Path.Combine(appDir, "live_status.py"))
                && File.Exists(Path.Combine(appDir, "auth_live.py"))
            )
            {
                return new PythonRuntimePaths(fullDir, exe, appDir);
            }
        }

        return null;
    }
}

/// <summary>
/// Manages one isolated Python subprocess launched with `-I -B -S -u -X utf8`,
/// bound to a Win32 Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`), with serialized
/// UTF-8 (no BOM) stdin writes and background byte-buffered JSON line decoding.
/// </summary>
public sealed class PythonProcessSession<TEvent> : IAsyncDisposable
    where TEvent : class
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Win32JobObject _job = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Process _process;
    private readonly Task _stdoutTask;
    private readonly Task _stderrTask;
    private int _disposed;

    private PythonProcessSession(
        Process process,
        Func<ReadOnlySpan<byte>, TEvent?> parser,
        Action<TEvent> onEvent,
        Action? onExited
    )
    {
        _process = process;
        _job.TryAssignProcess(process);

        _stderrTask = Task.Run(async () =>
        {
            try
            {
                await process.StandardError.BaseStream.CopyToAsync(Stream.Null, 4096).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                // Stopping the worker can close the redirected pipe while it is being drained.
            }
        });

        _stdoutTask = Task.Run(async () =>
        {
            var reader = new JsonLineReader<TEvent>(parser);
            var buf = new byte[4096];
            try
            {
                var stream = process.StandardOutput.BaseStream;
                int n;
                while ((n = await stream.ReadAsync(buf.AsMemory()).ConfigureAwait(false)) > 0)
                {
                    foreach (var item in reader.Feed(buf.AsSpan(0, n)))
                    {
                        onEvent(item);
                    }
                }
            }
            catch
            {
                // Read and callback failures end this session through the same exit notification as EOF.
            }
            finally
            {
                onExited?.Invoke();
            }
        });
    }

    public bool IsRunning
    {
        get
        {
            try
            {
                return !_process.HasExited;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                return false;
            }
        }
    }

    public static PythonProcessSession<TEvent> Start(
        PythonRuntimePaths runtime,
        string scriptFileName,
        IEnumerable<string> scriptArguments,
        Func<ReadOnlySpan<byte>, TEvent?> parser,
        Action<TEvent> onEvent,
        Action? onExited = null
    )
    {
        var scriptPath = runtime.ScriptPath(scriptFileName);
        if (!File.Exists(scriptPath))
        {
            throw new FileNotFoundException($"Missing Python entrypoint: {scriptPath}", scriptPath);
        }

        var psi = new ProcessStartInfo
        {
            FileName = runtime.PythonExecutable,
            WorkingDirectory = runtime.RuntimeDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-I");
        psi.ArgumentList.Add("-B");
        psi.ArgumentList.Add("-S");
        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add("-X");
        psi.ArgumentList.Add("utf8");
        psi.ArgumentList.Add(scriptPath);
        foreach (var arg in scriptArguments)
        {
            psi.ArgumentList.Add(arg);
        }

        var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to launch {scriptFileName}.");
        }

        return new PythonProcessSession<TEvent>(process, parser, onEvent, onExited);
    }

    public Task WriteLineAsync(string line, CancellationToken cancellationToken = default)
    {
        var clean = ProtocolParsers.SanitizeStdinLine(line);
        return WriteBytesAsync(Utf8NoBom.GetBytes(clean + "\n"), cancellationToken);
    }

    public async Task WriteBytesAsync(byte[] bytes, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || !IsRunning)
            {
                return;
            }

            var stream = _process.StandardInput.BaseStream;
            await stream.WriteAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task CloseInputAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CloseInput();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void CloseInput()
    {
        try
        {
            _process.StandardInput.Close();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // The worker may have exited before the input pipe was closed.
        }
    }

    private static async Task WaitForReaderAsync(Task reader, int timeoutMs)
    {
        try
        {
            await reader.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            // A timed-out or closed reader must not block process disposal.
        }
    }

    public async Task StopAsync(int gracefulTimeoutMs = 1000)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CloseInput();
        try
        {
            if (!_process.HasExited)
            {
                using var cts = new CancellationTokenSource(gracefulTimeoutMs);
                try
                {
                    await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Closing the Job Object with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE terminates the tree.
                    try
                    {
                        _process.Kill(entireProcessTree: true);
                        using var killTimeout = new CancellationTokenSource(1000);
                        await _process.WaitForExitAsync(killTimeout.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or OperationCanceledException or NotSupportedException)
                    {
                    }
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
        }
        finally
        {
            _job.Dispose();
            await WaitForReaderAsync(_stdoutTask, 400).ConfigureAwait(false);
            await WaitForReaderAsync(_stderrTask, 200).ConfigureAwait(false);

            _process.Dispose();
            _writeLock.Dispose();
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}

/// <summary>
/// Production IRoomWorker launching bridge.py via PythonHost with isolated flags and Job Object lifecycle.
/// </summary>
public sealed class PythonRoomWorker : IRoomWorker
{
    private readonly PythonRuntimePaths _runtime;
    private PythonProcessSession<BridgeEvent>? _session;

    public PythonRoomWorker(PythonRuntimePaths runtime)
    {
        _runtime = runtime;
    }

    public async Task StartAsync(
        string siteCode,
        string sessionDirectory,
        string roomAddress,
        string? authJson,
        Action<BridgeEvent> onEvent,
        Action onExited,
        CancellationToken cancellationToken
    )
    {
        await StopAsync(cancellationToken).ConfigureAwait(false);

        var args = new List<string> { siteCode, sessionDirectory };
        var hasAuth = !string.IsNullOrWhiteSpace(authJson);
        if (hasAuth)
        {
            args.Add("--auth-stdin");
        }

        var session = PythonProcessSession<BridgeEvent>.Start(
            _runtime,
            "bridge.py",
            args,
            ProtocolParsers.TryParseStringMapEvent,
            onEvent,
            onExited
        );
        _session = session;

        await session.WriteLineAsync(roomAddress, cancellationToken).ConfigureAwait(false);
        if (hasAuth)
        {
            await session.WriteLineAsync(authJson!, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task SendCommandAsync(BridgeCommand command, CancellationToken cancellationToken)
    {
        if (_session is not { IsRunning: true } session)
        {
            throw new IOException("Room worker has exited.");
        }
        await session.WriteBytesAsync(command.ToUtf8LineBytes(), cancellationToken).ConfigureAwait(false);
        if (!session.IsRunning)
        {
            throw new IOException("Room worker disconnected during command.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) =>
        Interlocked.Exchange(ref _session, null)?.StopAsync() ?? Task.CompletedTask;

    public ValueTask DisposeAsync() => new(StopAsync(CancellationToken.None));
}

/// <summary>
/// Production IStatusCheckerWorker launching live_status.py with isolated flags and Job Object lifecycle.
/// </summary>
public sealed class PythonStatusCheckerWorker : IStatusCheckerWorker
{
    private readonly PythonRuntimePaths _runtime;
    private PythonProcessSession<StatusResult>? _session;

    public PythonStatusCheckerWorker(PythonRuntimePaths runtime)
    {
        _runtime = runtime;
    }

    public async Task RunAsync(
        IReadOnlyList<string> addresses,
        Action<StatusResult> onResult,
        Action onCompleted,
        CancellationToken cancellationToken
    )
    {
        await StopAsync(cancellationToken).ConfigureAwait(false);

        var session = PythonProcessSession<StatusResult>.Start(
            _runtime,
            "live_status.py",
            ["--with-author"],
            ProtocolParsers.TryParseStatusLine,
            onResult,
            onCompleted
        );
        _session = session;

        var payload = JsonSerializer.Serialize(addresses);
        await session.WriteLineAsync(payload, cancellationToken).ConfigureAwait(false);
        await session.CloseInputAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken) =>
        Interlocked.Exchange(ref _session, null)?.StopAsync() ?? Task.CompletedTask;

    public ValueTask DisposeAsync() => new(StopAsync(CancellationToken.None));
}

/// <summary>
/// Production IAuthWorker launching auth_live.py for optional Bilibili / Douyu official QR login.
/// </summary>
public sealed class PythonAuthWorker : IAuthWorker
{
    private readonly PythonRuntimePaths _runtime;
    private PythonProcessSession<BridgeEvent>? _session;

    public PythonAuthWorker(PythonRuntimePaths runtime)
    {
        _runtime = runtime;
    }

    public bool IsRunning => _session?.IsRunning == true;

    public async Task StartAsync(
        string siteCode,
        Action<BridgeEvent> onEvent,
        Action onExited,
        CancellationToken cancellationToken
    )
    {
        await StopAsync(cancellationToken).ConfigureAwait(false);

        _session = PythonProcessSession<BridgeEvent>.Start(
            _runtime,
            "auth_live.py",
            [siteCode],
            ProtocolParsers.TryParseStringMapEvent,
            onEvent,
            onExited
        );
    }

    public async Task SendCommandAsync(AuthCommand command, CancellationToken cancellationToken)
    {
        if (_session is { IsRunning: true } session)
        {
            await session.WriteBytesAsync(command.ToUtf8LineBytes(), cancellationToken).ConfigureAwait(false);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) =>
        Interlocked.Exchange(ref _session, null)?.StopAsync(gracefulTimeoutMs: 500) ?? Task.CompletedTask;

    public ValueTask DisposeAsync() => new(StopAsync(CancellationToken.None));
}
