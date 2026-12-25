using System.IO;
using AIGeekTuner.Models.Sessions;
using AIGeekTuner.Models.Telemetry;
using AIGeekTuner.Services.Telemetry;
using AIGeekTuner.Services.Telemetry.Recording;

namespace AIGeekTuner.Tests.Services.Telemetry.Recording;

public class RecorderLifecycleTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ConcurrentStopsAndShutdown_SaveExactlyOnce()
    {
        var hub = new GatedHub();
        var store = new RecordingStore();
        var recorder = new TelemetryRecordingService(hub, store);
        Assert.True(recorder.Start(5000));
        await hub.Started.Task.WaitAsync(Timeout);
        var first = recorder.StopAsync();
        var second = recorder.StopAsync();
        var closing = recorder.FinalizeIfRecordingAsync(Timeout);
        hub.Release.SetResult();
        await Task.WhenAll(first, second, closing).WaitAsync(Timeout);
        Assert.Same(await first, await second);
        Assert.Equal(1, store.Writes);
    }

    [Fact]
    public async Task StoreInProgress_PreventsRestartAndIsAwaitedByShutdown()
    {
        var store = new RecordingStore { Block = true };
        var recorder = new TelemetryRecordingService(new GatedHub(open: true), store);
        Assert.True(recorder.Start(5000));
        var stop = Task.Run(recorder.StopAsync);
        try
        {
            await store.Saving.Task.WaitAsync(Timeout);
            var closing = recorder.FinalizeIfRecordingAsync(Timeout);
            Assert.False(recorder.Start(200));
            Assert.False(closing.IsCompleted);
            store.Release.SetResult();
            await closing.WaitAsync(Timeout);
        }
        finally
        {
            store.Release.TrySetResult();
            await stop.WaitAsync(Timeout);
            await recorder.StopAsync();
        }
        Assert.Equal(1, store.Writes);
    }

    [Fact]
    public async Task FailedSave_ReportsFailureAndClearsPreviousPath()
    {
        var store = new RecordingStore();
        var recorder = new TelemetryRecordingService(new GatedHub(open: true), store);
        Assert.True(recorder.Start(200));
        await recorder.StopAsync();
        Assert.NotNull(recorder.LastSavedPath);
        store.Fail = true;
        Assert.True(recorder.Start(200));
        var pathAtStart = recorder.LastSavedPath;
        await recorder.StopAsync();
        Assert.Null(pathAtStart);
        Assert.Null(recorder.LastSavedPath);
        Assert.Contains("保存", recorder.LastError);
        Assert.DoesNotContain("private-content", recorder.LastError);
    }

    [Fact]
    public async Task ThrowingSubscriber_DoesNotHideSamplesOrDefeatLimit()
    {
        var store = new RecordingStore();
        var recorder = new TelemetryRecordingService(new GatedHub(open: true), store, maxSamplesOverride: 1);
        var delivered = 0;
        recorder.SampleCaptured += _ => throw new InvalidOperationException("private-content");
        recorder.SampleCaptured += _ => Interlocked.Increment(ref delivered);
        Assert.True(recorder.Start(200));
        try
        {
            await store.Saving.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            await recorder.StopAsync();
        }
        Assert.Equal(1, delivered);
        Assert.Single(recorder.CurrentSession!.Samples);
        Assert.DoesNotContain(recorder.CurrentSession.Events, e => e.Detail.Contains("private-content"));
    }

    private sealed class GatedHub : ITelemetryHub
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public GatedHub(bool open = false)
        {
            if (open) Release.SetResult();
        }

        public async Task<TelemetrySnapshot> ReadAsync(CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Release.Task;
            return TelemetrySnapshot.Empty(DateTimeOffset.UtcNow);
        }
    }

    private sealed class RecordingStore : ITelemetrySessionStore
    {
        public readonly TaskCompletionSource Saving = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Writes;
        public bool Block, Fail;

        public string Save(TelemetryRecordingSession session)
        {
            Interlocked.Increment(ref Writes);
            Saving.TrySetResult();
            if (Block && !Release.Task.Wait(Timeout)) throw new TimeoutException();
            if (Fail) throw new IOException("private-content");
            return session.Id;
        }

        public IReadOnlyList<TelemetryRecordingSession> LoadAll(out IReadOnlyList<string> errors) =>
            throw new NotSupportedException();
        public TelemetryRecordingSession? Load(string sessionId) => throw new NotSupportedException();
        public bool Delete(string sessionId) => throw new NotSupportedException();
        public string PathOf(string sessionId) => throw new NotSupportedException();
    }
}
