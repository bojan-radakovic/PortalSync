using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;

namespace Integration.Tests;

/// <summary>
/// Starts PostgreSQL and RabbitMQ once for all tests. Set TEST_POSTGRES and TEST_RABBITMQ to use
/// running servers instead. The tests empty the queues, so never point them at shared ones.
/// </summary>
public sealed class Infrastructure : IAsyncLifetime
{
    private PostgreSqlContainer? _postgres;
    private RabbitMqContainer? _rabbitMq;

    public string Postgres { get; private set; } = Environment.GetEnvironmentVariable("TEST_POSTGRES") ?? "";
    public string RabbitMq { get; private set; } = Environment.GetEnvironmentVariable("TEST_RABBITMQ") ?? "";

    public async Task InitializeAsync()
    {
        if (Postgres == "")
        {
            _postgres = new PostgreSqlBuilder("postgres:18").Build();
            await _postgres.StartAsync();
            Postgres = _postgres.GetConnectionString();
        }

        if (RabbitMq == "")
        {
            _rabbitMq = new RabbitMqBuilder("rabbitmq:4.3-management").Build();
            await _rabbitMq.StartAsync();
            RabbitMq = _rabbitMq.GetConnectionString();
        }
    }

    public async Task DisposeAsync()
    {
        if (_postgres is not null)
        {
            await _postgres.DisposeAsync();
        }

        if (_rabbitMq is not null)
        {
            await _rabbitMq.DisposeAsync();
        }
    }
}

[CollectionDefinition(Name)]
public sealed class InfrastructureCollection : ICollectionFixture<Infrastructure>
{
    public const string Name = "Infrastructure";
}
