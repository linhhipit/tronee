using StackExchange.Redis;

namespace Tronee.Api.Infrastructure;

internal sealed class RedisConnection(ConfigurationOptions options) : IAsyncDisposable
{
    private readonly object gate = new();
    private Task<ConnectionMultiplexer>? connection;
    private bool disposed;

    public Task<ConnectionMultiplexer> GetAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (connection is null || connection.IsFaulted || connection.IsCanceled)
            {
                connection = ConnectionMultiplexer.ConnectAsync(options);
            }

            return connection.WaitAsync(cancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task<ConnectionMultiplexer>? pending;
        lock (gate)
        {
            disposed = true;
            pending = connection;
        }

        if (pending is not null)
        {
            ConnectionMultiplexer multiplexer;
            try
            {
                multiplexer = await pending;
            }
            catch (RedisException)
            {
                return;
            }

            await multiplexer.DisposeAsync();
        }
    }
}
