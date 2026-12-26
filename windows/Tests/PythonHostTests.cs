using System.Diagnostics;
using System.Text;
using Livenook.Core.Protocol;
using Livenook.Platform;
using Xunit;

namespace Livenook.Tests;

public sealed class PythonHostTests
{
    [Fact]
    public void RuntimeLocator_FindsStagedEmbeddedPythonWithAllThreeEntrypoints()
    {
        var runtime = PythonRuntimeLocator.TryLocate();
        Assert.NotNull(runtime);
        Assert.True(File.Exists(runtime!.PythonExecutable));
        Assert.True(File.Exists(runtime.ScriptPath("bridge.py")));
        Assert.True(File.Exists(runtime.ScriptPath("live_status.py")));
        Assert.True(File.Exists(runtime.ScriptPath("auth_live.py")));
    }

    [Fact]
    public async Task PythonHost_RunsAllThreeEntrypointsIsolatedAndDecodesEvents()
    {
        var runtime = PythonRuntimeLocator.TryLocate();
        Assert.NotNull(runtime);

        // 1. bridge.py via PythonRoomWorker (invalid input -> invalid event)
        var bridgeEvents = new List<BridgeEvent>();
        var exitedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tempDir = Path.Combine(Path.GetTempPath(), "livenook-p2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            await using var worker = new PythonRoomWorker(runtime!);
            await worker.StartAsync(
                "dy",
                tempDir,
                "https://example.invalid/unsupported",
                authJson: null,
                ev => { lock (bridgeEvents) { bridgeEvents.Add(ev); } },
                () => exitedTcs.TrySetResult(true),
                CancellationToken.None
            );

            await exitedTcs.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Contains(bridgeEvents, e => e.Kind == "invalid");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        // 2. live_status.py (empty address list -> clean exit)
        var statusExited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var statusResults = new List<StatusResult>();
        await using (var statusSession = PythonProcessSession<StatusResult>.Start(
            runtime!,
            "live_status.py",
            Array.Empty<string>(),
            ProtocolParsers.TryParseStatusLine,
            r => { lock (statusResults) { statusResults.Add(r); } },
            () => statusExited.TrySetResult(true)
        ))
        {
            await statusSession.WriteBytesAsync(Encoding.UTF8.GetBytes("[]"));
            await statusSession.CloseInputAsync();
            await statusExited.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Empty(statusResults);
        }

        // 3. auth_live.py (unsupported site -> error event)
        var authEvents = new List<BridgeEvent>();
        var authExited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var authSession = PythonProcessSession<BridgeEvent>.Start(
            runtime!,
            "auth_live.py",
            ["dy"],
            ProtocolParsers.TryParseStringMapEvent,
            e => { lock (authEvents) { authEvents.Add(e); } },
            () => authExited.TrySetResult(true)
        ))
        {
            await authExited.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Contains(authEvents, e => e.Kind == "error");
        }
    }

    [Fact]
    public async Task Win32JobObject_KillsChildPythonImmediatelyWhenJobCloses()
    {
        var runtime = PythonRuntimeLocator.TryLocate();
        Assert.NotNull(runtime);

        var psi = new ProcessStartInfo
        {
            FileName = runtime!.PythonExecutable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        psi.ArgumentList.Add("-I");
        psi.ArgumentList.Add("-B");
        psi.ArgumentList.Add("-S");
        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("import time; print('ready', flush=True); time.sleep(60)");

        using var proc = Process.Start(psi)!;
        using (var job = new Win32JobObject())
        {
            Assert.True(job.TryAssignProcess(proc));
            var ready = await proc.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("ready", ready);
            Assert.False(proc.HasExited);
        }

        // Disposing Win32JobObject closes the job handle -> OS must terminate the child immediately.
        await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(proc.HasExited);
    }
}
