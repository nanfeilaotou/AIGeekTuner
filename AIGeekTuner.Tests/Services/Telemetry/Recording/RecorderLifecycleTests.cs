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
    public async Task StalledCheckpoint_DoesNotStopSampling_AndFinalSaveWaitsForTheSnapshot()
    {
        var store = new GatedJournal();
        var recorder = new TelemetryRecordingService(new GatedHub(open: true), store, maxSamplesOverride: 11);
        var ninth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.SampleCaptured += s => { if (s.Sequence == 9) ninth.TrySetResult(); };
        Assert.True(recorder.Start(200));
        try
        {
            var snapshot = await store.First.Task.WaitAsync(Timeout);
            await ninth.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Single(snapshot.Samples);
            Assert.Single(snapshot.Events);
            Assert.NotSame(recorder.CurrentSession!.LatestSources, snapshot.LatestSources);
            Assert.NotSame(recorder.CurrentSession!.InitialSources, snapshot.InitialSources);
            Assert.Equal(1, store.Attempts);
            var ending = recorder.StopAsync();
            Assert.False(ending.IsCompleted);
            Assert.False(store.Saving.Task.IsCompleted);
            Assert.True(store.Lease.CanWrite);
            store.Proceed.SetResult();
            var saved = await ending.WaitAsync(Timeout);
            Assert.InRange(saved!.Samples.Count, 9, 11);
            Assert.Equal(1, store.Writes);
            Assert.False(store.Lease.CanWrite);
        }
        finally
        {
            store.Proceed.TrySetResult();
            await recorder.StopAsync().WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task FailedFirstCheckpoint_RetriesTheWholeOutstandingPrefixOnlyOnceAtANormalBoundary()
    {
        var store = new GatedJournal { FailFirst = true };
        store.Proceed.SetResult();
        var recorder = new TelemetryRecordingService(new GatedHub(open: true), store, maxSamplesOverride: 12);
        Assert.True(recorder.Start(200));
        try
        {
            var retry = await store.Retried.Task.WaitAsync(Timeout);
            Assert.Single((await store.First.Task).Samples);
            Assert.Single((await store.First.Task).Events);
            Assert.Equal(Enumerable.Range(1, 8), retry.Samples.Select(s => s.Sequence));
            Assert.Equal(8, retry.Events.Count);
            Assert.Equal(2, store.Attempts);
        }
        finally { await recorder.StopAsync().WaitAsync(Timeout); }
        Assert.Equal(1, store.Writes);
        Assert.Null(recorder.LastError);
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

    private sealed class GatedJournal : RecordingStore, IRecordingJournal
    {
        public readonly MemoryStream Lease = new();
        public readonly TaskCompletionSource<TelemetryRecordingSession> First = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<TelemetryRecordingSession> Retried = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Proceed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Attempts;
        public bool FailFirst;
        public string? Warning => null;
        public IDisposable Acquire(string id) => Lease;
        public void Checkpoint(TelemetryRecordingSession data)
        {
            if (Interlocked.Increment(ref Attempts) == 1)
            {
                First.SetResult(data);
                if (!Proceed.Task.Wait(Timeout)) throw new TimeoutException();
                if (FailFirst) throw new IOException("forced test failure");
            }
            else Retried.TrySetResult(data);
        }
    }

    private class RecordingStore : ITelemetrySessionStore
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
