using Microsoft.Extensions.Logging;
using Npgsql;

namespace EventSourcingCqrs.Infrastructure.EventStore.Postgres;

// LISTEN is a latency optimization for both queue processors. The first
// subscription must succeed before the host is ready. Later disconnects
// leave the poll loop running while a fresh connection subscribes.
internal sealed class PostgresNotificationListener(
    INpgsqlConnectionFactory factory, string channel, TimeSpan idlePollInterval,
    TimeProvider timeProvider, ILogger logger)
{
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan BatchBackoff = TimeSpan.FromSeconds(5);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _notification = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Ready => _ready.Task;

    // BackgroundService owns the cancellation token and drains both loops on
    // shutdown. Neither task outlives a worker or needs a separate StopAsync.
    public async Task RunAsync(Func<CancellationToken, Task<int>> processBatch, CancellationToken ct)
    {
        var listener = ListenAsync(ct);
        await Ready;
        await Task.WhenAll(listener, PollAsync(processBatch, ct));
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        while (true)
        {
            try
            {
                // Own the lease before issuing LISTEN. Even a failed command
                // or a cancelled startup returns the connection to its pool.
                await using var connection = await factory.OpenConnectionAsync(ct);
                await using (var command = connection.CreateCommand())
                {
                    command.CommandText = $"LISTEN \"{channel.Replace("\"", "\"\"")}\"";
                    await command.ExecuteNonQueryAsync(ct);
                }

                connection.Notification += OnNotification;
                try
                {
                    _ready.TrySetResult();
                    while (!ct.IsCancellationRequested)
                        await connection.WaitAsync(ct);
                    return;
                }
                finally
                {
                    connection.Notification -= OnNotification;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _ready.TrySetCanceled(ct);
                return;
            }
            catch (Exception ex)
            {
                if (_ready.TrySetException(ex)) return;
                logger.LogWarning(ex, "LISTEN on {Channel} failed. Retrying in {Delay}", channel, ReconnectDelay);
                await Task.Delay(ReconnectDelay, ct);
            }
        }
    }

    private void OnNotification(object? sender, NpgsqlNotificationEventArgs e)
        => Volatile.Read(ref _notification).TrySetResult();

    private async Task PollAsync(Func<CancellationToken, Task<int>> processBatch, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // A notification arriving during the batch must wake this wait.
                var signal = Volatile.Read(ref _notification);
                if (await processBatch(ct) != 0) continue;

                using var timer = timeProvider.CreateTimer(
                    static state => ((TaskCompletionSource)state!).TrySetResult(),
                    signal, idlePollInterval, Timeout.InfiniteTimeSpan);
                await signal.Task.WaitAsync(ct);
                Volatile.Write(ref _notification, new(TaskCreationOptions.RunContinuationsAsynchronously));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Batch for {Channel} failed. Retrying in {Delay}", channel, BatchBackoff);
                await Task.Delay(BatchBackoff, timeProvider, ct);
            }
        }
    }
}
