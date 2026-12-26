using Livenook.Core.Media;
using Xunit;

namespace Livenook.Tests;

public sealed class BoundedByteQueueTests
{
    [Fact]
    public void Rebuffer_OnlyWaitsAfterStarvationAndRelaxesAfterStableInput()
    {
        var policy = new RebufferPolicy();
        const int capacity = 4 * 1024 * 1024;
        Assert.Equal(Timeout.Infinite, policy.WaitMilliseconds(0, 0, capacity));
        policy.OnWrite(1500, 500000);
        Assert.Equal(0, policy.WaitMilliseconds(1500, 500000, capacity));
        policy.OnWrite(3500, 500000);

        policy.WaitMilliseconds(3600, 0, capacity);
        Assert.Equal(0, policy.WaitMilliseconds(3900, 512, capacity));
        policy.WaitMilliseconds(4000, 0, capacity);
        Assert.Equal(650, policy.WaitMilliseconds(5000, 512, capacity));
        Assert.Equal(0, policy.WaitMilliseconds(5100, 325000, capacity));
        policy.WaitMilliseconds(6000, 0, capacity);
        Assert.Equal(1150, policy.WaitMilliseconds(7000, 512, capacity));
        Assert.Equal(0, policy.WaitMilliseconds(8150, 512, capacity));
        policy.WaitMilliseconds(41000, 0, capacity);
        Assert.Equal(650, policy.WaitMilliseconds(42000, 512, capacity));
        Assert.Equal(0, policy.WaitMilliseconds(42000, 3072, 4096));
    }

    [Fact]
    public async Task AdaptiveQueue_CancelWakesReaderAndCompletionDrainsTail()
    {
        var queue = new BoundedByteQueue(4096, adaptive: true);
        var read = Task.Run(() => queue.ReadBlocking(new byte[100]));
        queue.Cancel();
        Assert.Equal(-1, await read.WaitAsync(TimeSpan.FromSeconds(2)));

        queue = new BoundedByteQueue(4096, adaptive: true);
        Assert.True(await queue.WriteAsync(new byte[127], CancellationToken.None));
        queue.Complete();
        Assert.Equal(127, queue.ReadBlocking(new byte[1024]));
        Assert.Equal(0, queue.ReadBlocking(new byte[1024]));
    }

    [Fact]
    public async Task WriteAndRead_PreservesOrderAcrossRingWraparoundAndCleanEof()
    {
        var queue = new BoundedByteQueue(4096);
        var payload = new byte[12000];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i * 31 + 7);
        }

        var writerTask = Task.Run(async () =>
        {
            var ok = await queue.WriteAsync(payload, CancellationToken.None);
            Assert.True(ok);
            queue.Complete();
        });

        var output = new MemoryStream();
        var chunk = new byte[1024];
        while (true)
        {
            var n = queue.ReadBlocking(chunk);
            if (n == 0)
            {
                break;
            }

            Assert.True(n > 0);
            output.Write(chunk, 0, n);
        }

        await writerTask;
        Assert.Equal(payload, output.ToArray());
    }

    [Fact]
    public async Task ReadBlocking_WakesImmediatelyWithMinusOneOnCancelWhenEmpty()
    {
        var queue = new BoundedByteQueue(4096);
        var readStarted = new ManualResetEventSlim(false);
        var readTask = Task.Run(() =>
        {
            readStarted.Set();
            return queue.ReadBlocking(new byte[256]);
        });

        Assert.True(readStarted.Wait(TimeSpan.FromSeconds(2)));
        await Task.Delay(50);
        queue.Cancel();

        var result = await readTask.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(-1, result);
    }

    [Fact]
    public async Task WriteAsync_AppliesBackpressureWhenFullAndUnblocksOnCancel()
    {
        var queue = new BoundedByteQueue(4096);
        using var cts = new CancellationTokenSource();

        Assert.True(await queue.WriteAsync(new byte[4096], cts.Token));
        Assert.Equal(4096, queue.BufferedBytes);

        var blockedWrite = queue.WriteAsync(new byte[512], cts.Token).AsTask();
        await Task.Delay(60);
        Assert.False(blockedWrite.IsCompleted);

        queue.Cancel();
        cts.Cancel();

        var writeResult = await blockedWrite.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(writeResult);
        Assert.Equal(-1, queue.ReadBlocking(new byte[64]));
    }

    [Fact]
    public async Task Fault_WakesBlockedReaderWithMinusOne()
    {
        var queue = new BoundedByteQueue(4096);
        var reader = Task.Run(() => queue.ReadBlocking(new byte[128]));
        await Task.Delay(50);
        queue.Fault();

        var result = await reader.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(-1, result);
    }
}
