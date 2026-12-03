using Serilog;

namespace CosmosLab.LTRTool;

public sealed class RequestChargeThrottle
{
    private readonly double maxRuPerSecond;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ILogger logger;
    private readonly TimeProvider timeProvider;
    private double available;
    private long lastTimestamp;

    public RequestChargeThrottle(
        double maxRuPerSecond,
        ILogger logger,
        TimeProvider? timeProvider = null)
    {
        if (!double.IsFinite(maxRuPerSecond) || maxRuPerSecond <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxRuPerSecond), "The export RU cap must be positive.");
        }
        ArgumentNullException.ThrowIfNull(logger);
        this.maxRuPerSecond = maxRuPerSecond;
        this.logger = logger.ForContext<RequestChargeThrottle>();
        this.timeProvider = timeProvider ?? TimeProvider.System;
        lastTimestamp = this.timeProvider.GetTimestamp();
        available = maxRuPerSecond;
    }

    public async ValueTask<TokenBucketLease> AcquireAsync(
        double requestCharge,
        CancellationToken cancellationToken)
    {
        if (!double.IsFinite(requestCharge) || requestCharge < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(requestCharge), "The request charge must be finite and nonnegative.");
        }
        if (requestCharge == 0)
        {
            return new TokenBucketLease(requestCharge, 0);
        }

        TimeSpan delay;
        await gate.WaitAsync(cancellationToken);
        try
        {
            var now = timeProvider.GetTimestamp();
            var elapsed = timeProvider.GetElapsedTime(lastTimestamp, now).TotalSeconds;
            var balance = Math.Min(
                maxRuPerSecond, available + elapsed * maxRuPerSecond) - requestCharge;
            var delayMilliseconds = Math.Ceiling(
                Math.Max(0, -balance / maxRuPerSecond * 1000));
            if (!double.IsFinite(delayMilliseconds) ||
                delayMilliseconds > uint.MaxValue - 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(requestCharge),
                    "The accumulated request charge exceeds the supported throttle wait.");
            }
            delay = TimeSpan.FromMilliseconds(delayMilliseconds);
            // Responses have already consumed RU, so canceled waits must not refund reservations.
            available = balance;
            lastTimestamp = now;
        }
        finally
        {
            gate.Release();
        }

        if (delay > TimeSpan.Zero)
        {
            logger.Debug(
                "RU throttle wait scheduled. RequestCharge={RequestCharge} " +
                "MaxRuPerSecond={MaxRuPerSecond} DelayMilliseconds={DelayMilliseconds}",
                requestCharge, maxRuPerSecond, delay.TotalMilliseconds);
            try
            {
                await Task.Delay(delay, timeProvider, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                logger.Information(
                    "RU throttle wait canceled; consumed RU remains charged. " +
                    "RequestCharge={RequestCharge} MaxRuPerSecond={MaxRuPerSecond} " +
                    "DelayMilliseconds={DelayMilliseconds}",
                    requestCharge, maxRuPerSecond, delay.TotalMilliseconds);
                throw;
            }
        }
        return new TokenBucketLease(requestCharge, delay.TotalMilliseconds);
    }
}
