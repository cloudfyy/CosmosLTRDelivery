using Microsoft.Extensions.Time.Testing;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace CosmosLab.LTRTool.Tests;

[TestClass]
public sealed class RequestChargeThrottleTests
{
    [TestMethod]
    public async Task PartialBalanceWaitsOnlyForTheMissingRu()
    {
        var time = new FakeTimeProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        var throttle = new RequestChargeThrottle(1000, logger, time);
        await throttle.AcquireAsync(500, CancellationToken.None);

        var waiting = throttle.AcquireAsync(1000, CancellationToken.None).AsTask();
        time.Advance(TimeSpan.FromMilliseconds(499));
        Assert.IsFalse(waiting.IsCompleted);

        time.Advance(TimeSpan.FromMilliseconds(1));
        var lease = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(500d, lease.DelayMilliseconds);
        Assert.AreEqual(1000d, lease.RequestCharge);
    }

    [TestMethod]
    public async Task OversizedChargesAreFullyAccounted()
    {
        var time = new FakeTimeProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        var throttle = new RequestChargeThrottle(100, logger, time);

        var waiting = throttle.AcquireAsync(1000, CancellationToken.None).AsTask();
        time.Advance(TimeSpan.FromMilliseconds(8999));
        Assert.IsFalse(waiting.IsCompleted);

        time.Advance(TimeSpan.FromMilliseconds(1));
        var lease = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(9000d, lease.DelayMilliseconds);

        var next = throttle.AcquireAsync(100, CancellationToken.None).AsTask();
        Assert.IsFalse(next.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual(
            1000d, (await next.WaitAsync(TimeSpan.FromSeconds(5))).DelayMilliseconds);
    }

    [TestMethod]
    public async Task ConcurrentWaitersReserveDistinctBudget()
    {
        var time = new FakeTimeProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        var throttle = new RequestChargeThrottle(1000, logger, time);
        await throttle.AcquireAsync(1000, CancellationToken.None);

        var first = throttle.AcquireAsync(500, CancellationToken.None).AsTask();
        var second = throttle.AcquireAsync(1000, CancellationToken.None).AsTask();
        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.AreEqual(
            500d, (await first.WaitAsync(TimeSpan.FromSeconds(5))).DelayMilliseconds);
        Assert.IsFalse(second.IsCompleted);

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual(
            1500d, (await second.WaitAsync(TimeSpan.FromSeconds(5))).DelayMilliseconds);

        time.Advance(TimeSpan.FromSeconds(10));
        var burst = throttle.AcquireAsync(1500, CancellationToken.None).AsTask();
        Assert.IsFalse(burst.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.AreEqual(
            500d, (await burst.WaitAsync(TimeSpan.FromSeconds(5))).DelayMilliseconds);
    }

    [TestMethod]
    public async Task CanceledWaitRetainsConsumedRuAndLogsStructuredContext()
    {
        var time = new FakeTimeProvider();
        var sink = new RecordingLogSink();
        using var logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Sink(sink)
            .CreateLogger();
        var throttle = new RequestChargeThrottle(1000, logger, time);
        await throttle.AcquireAsync(1000, CancellationToken.None);
        Assert.HasCount(0, sink.Events);
        using var cancellation = new CancellationTokenSource();

        var waiting = throttle.AcquireAsync(1000, cancellation.Token).AsTask();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => waiting.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.HasCount(2, sink.Events);
        Assert.AreEqual(LogEventLevel.Debug, sink.Events[0].Level);
        var canceled = sink.Events[1];
        Assert.AreEqual(LogEventLevel.Information, canceled.Level);
        Assert.AreEqual(new ScalarValue(1000d), canceled.Properties["RequestCharge"]);
        Assert.AreEqual(new ScalarValue(1000d), canceled.Properties["MaxRuPerSecond"]);
        Assert.AreEqual(new ScalarValue(1000d), canceled.Properties["DelayMilliseconds"]);
        Assert.AreEqual(
            new ScalarValue(typeof(RequestChargeThrottle).FullName),
            canceled.Properties["SourceContext"]);

        var next = throttle.AcquireAsync(1000, CancellationToken.None).AsTask();
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.IsFalse(next.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual(
            2000d, (await next.WaitAsync(TimeSpan.FromSeconds(5))).DelayMilliseconds);
    }

    [TestMethod]
    public async Task AlreadyCanceledCallsDoNotReserveBudget()
    {
        var time = new FakeTimeProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        var throttle = new RequestChargeThrottle(1000, logger, time);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => throttle.AcquireAsync(1000, cancellation.Token).AsTask());

        var lease = await throttle.AcquireAsync(1000, CancellationToken.None);
        Assert.AreEqual(0d, lease.DelayMilliseconds);
    }

    [TestMethod]
    [DataRow(-1d)]
    [DataRow(double.NaN)]
    [DataRow(double.PositiveInfinity)]
    [DataRow(double.NegativeInfinity)]
    [DataRow(double.MaxValue)]
    public async Task InvalidChargesFailWithoutConsumingBudget(double charge)
    {
        var time = new FakeTimeProvider();
        using var logger = new LoggerConfiguration().CreateLogger();
        var throttle = new RequestChargeThrottle(1000, logger, time);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => throttle.AcquireAsync(charge, CancellationToken.None).AsTask());

        var zero = await throttle.AcquireAsync(0, CancellationToken.None);
        Assert.AreEqual(0d, zero.DelayMilliseconds);
        var lease = await throttle.AcquireAsync(1000, CancellationToken.None);
        Assert.AreEqual(0d, lease.DelayMilliseconds);
    }

    private sealed class RecordingLogSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
