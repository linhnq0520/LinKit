using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace LinKit.Messaging.RabbitMQ;

/// <summary>
/// Owns the single long-lived AMQP connection used by producers and consumers.
/// </summary>
/// <remarks>
/// The connection is created lazily on first use and recreated when it is no longer open, so a broker restart does not
/// require an application restart. Automatic and topology recovery are enabled.
/// </remarks>
public sealed class RabbitMqConnectionFactory : IDisposable
{
    private readonly ConnectionFactory _factory;
    private readonly ILogger<RabbitMqConnectionFactory>? _logger;
    private readonly object _syncRoot = new();
    private IConnection? _connection;
    private bool _disposed;

    /// <summary>Creates the factory from validated options.</summary>
    /// <param name="serviceProvider">Provider used to resolve the optional logger.</param>
    /// <param name="options">Broker settings; an empty virtual host falls back to <c>/</c>.</param>
    public RabbitMqConnectionFactory(
        IServiceProvider serviceProvider,
        IOptions<RabbitMqOptions> options
    )
    {
        _logger = serviceProvider.GetService<ILogger<RabbitMqConnectionFactory>>();
        _factory = new ConnectionFactory
        {
            HostName = options.Value.HostName,
            UserName = options.Value.UserName,
            Password = options.Value.Password,
            Port = options.Value.Port,
            VirtualHost = string.IsNullOrEmpty(options.Value.VirtualHost)
                ? "/"
                : options.Value.VirtualHost,
            DispatchConsumersAsync = true,
            AutomaticRecoveryEnabled = true,
            TopologyRecoveryEnabled = true,
            NetworkRecoveryInterval = TimeSpan.FromSeconds(5),
            ConsumerDispatchConcurrency = options.Value.DispatchConcurrency,
            RequestedHeartbeat = options.Value.RequestedHeartbeat,
        };

        if (options.Value.UseTls)
        {
            _factory.Ssl.Enabled = true;
            _factory.Ssl.ServerName = options.Value.HostName;
            _factory.Ssl.Version = System.Security.Authentication.SslProtocols.Tls12
                | System.Security.Authentication.SslProtocols.Tls13;
        }
    }

    /// <summary>Whether the factory currently holds an open connection, without creating one.</summary>
    /// <remarks>Health checks use this instead of <see cref="GetConnection"/> so a broker outage cannot block the
    /// health endpoint on a synchronous connect attempt.</remarks>
    public bool IsConnected => _connection is { IsOpen: true };

    /// <summary>Returns the open connection, connecting (or reconnecting) when necessary.</summary>
    /// <returns>A connection whose <c>IsOpen</c> is <see langword="true"/>.</returns>
    /// <exception cref="global::RabbitMQ.Client.Exceptions.BrokerUnreachableException">The broker cannot be reached.</exception>
    public IConnection GetConnection()
    {
        if (_connection is { IsOpen: true })
            return _connection;

        lock (_syncRoot)
        {
            if (_connection is { IsOpen: true })
                return _connection;

            _logger?.LogInformation(
                "Connecting to RabbitMQ at {HostName}:{Port}...",
                _factory.HostName,
                _factory.Port
            );

            // Create the replacement before disposing the previous connection: disposing a connection that is still
            // inside the client's automatic-recovery cycle turns a recoverable blip into a permanent outage.
            var previous = _connection;
            var created = _factory.CreateConnection();
            _connection = created;

            if (previous is not null)
            {
                try
                {
                    previous.Dispose();
                }
                catch
                {
                    // Ignore dispose errors on a dead connection.
                }
            }

            return created;
        }
    }

    /// <summary>Disposes the underlying connection. Dispose errors are ignored because the socket may already be gone.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            _connection?.Dispose();
        }
        catch
        {
            // Ignore dispose errors
        }
    }
}
