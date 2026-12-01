using System.Globalization;
using Gremlin.Net.Driver;
using Gremlin.Net.Driver.Exceptions;
using Gremlin.Net.Structure.IO.GraphSON;
using Serilog;
using System.Text.Json;

namespace CosmosLab.LTRTool;

public sealed class GremlinQueryExecutor(RequestChargeThrottle throttle, ILogger logger)
{
    public static GremlinClient CreateClient(
        string host,
        string database,
        string graph,
        string key) =>
        new(
            new GremlinServer(host, 443, enableSsl: true,
                username: $"/dbs/{database}/colls/{graph}", password: key),
            new GraphSON2Reader(),
            new GraphSON2Writer(),
            GremlinClient.GraphSON2MimeType,
            new ConnectionPoolSettings { PoolSize = 1 });

    public async Task<ResultSet<T>> SubmitAsync<T>(
        GremlinClient client,
        string query,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 7;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var result = await client.SubmitAsync<T>(query).WaitAsync(
                    TimeSpan.FromSeconds(60), cancellationToken);
                await throttle.AcquireAsync(ReadRequestCharge(result), cancellationToken);
                return result;
            }
            catch (ResponseException error) when (attempt < maxAttempts && IsTransient(error))
            {
                var delay = GetRetryDelay(error, attempt);
                logger.Warning(error,
                    "Gremlin 429/timeout; retry {Attempt}/{Maximum} in {DelayMs:F0} ms. Status={Status}",
                    attempt, maxAttempts - 1, delay.TotalMilliseconds, error.StatusCode);
                await Task.Delay(delay, cancellationToken);
            }
            catch (TimeoutException) when (attempt < maxAttempts)
            {
                var delay = TimeSpan.FromMilliseconds(Math.Min(
                    250 * Math.Pow(2, attempt - 1), 30_000));
                logger.Warning(
                    "Gremlin timed out; retry {Attempt}/{Maximum} in {DelayMs:F0} ms",
                    attempt, maxAttempts - 1, delay.TotalMilliseconds);
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    public async Task<GremlinQueryPage> SubmitJsonAsync(
        GremlinClient client,
        string query,
        CancellationToken cancellationToken)
    {
        var rows = await SubmitAsync<Dictionary<string, object>>(
            client, query, cancellationToken);
        var jsonRows = rows.Select(row =>
        {
            using var document = JsonDocument.Parse(
                JsonSerializer.Serialize(row, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            return document.RootElement.Clone();
        }).ToArray();
        return new GremlinQueryPage(jsonRows, ReadRequestCharge(rows));
    }

    public static double ReadRequestCharge<T>(ResultSet<T> result)
    {
        var value = result.StatusAttributes
            .FirstOrDefault(attribute =>
                attribute.Key.Equals("x-ms-request-charge", StringComparison.OrdinalIgnoreCase))
            .Value;
        if (value is null)
        {
            return 0;
        }
        if (!double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture),
                NumberStyles.Float, CultureInfo.InvariantCulture, out var charge) ||
            !double.IsFinite(charge) || charge < 0)
        {
            throw new InvalidDataException("Gremlin returned an invalid x-ms-request-charge value.");
        }
        return charge;
    }

    private static bool IsTransient(ResponseException error)
    {
        if ((int)error.StatusCode == 429 ||
            error.StatusCode.ToString().Contains("Timeout", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var text = string.Join(" ",
            error.StatusAttributes.Select(attribute => $"{attribute.Key}={attribute.Value}")) +
            " " + error.Message;
        return text.Contains("429", StringComparison.Ordinal) ||
            text.Contains("TooManyRequests", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("RequestRateTooLarge", StringComparison.OrdinalIgnoreCase);
    }

    private static TimeSpan GetRetryDelay(ResponseException error, int attempt)
    {
        var retryAfter = error.StatusAttributes.FirstOrDefault(attribute =>
            attribute.Key.Contains("retry", StringComparison.OrdinalIgnoreCase) &&
            attribute.Key.Contains("ms", StringComparison.OrdinalIgnoreCase)).Value;
        if (double.TryParse(Convert.ToString(retryAfter, CultureInfo.InvariantCulture),
                NumberStyles.Float, CultureInfo.InvariantCulture, out var milliseconds) &&
            double.IsFinite(milliseconds) && milliseconds is >= 0 and <= 30_000)
        {
            return TimeSpan.FromMilliseconds(milliseconds);
        }
        if (retryAfter is not null)
        {
            throw new InvalidDataException(
                "Gremlin returned an invalid or excessive retry-after value.", error);
        }
        return TimeSpan.FromMilliseconds(Math.Min(250 * Math.Pow(2, attempt - 1), 30_000));
    }
}
