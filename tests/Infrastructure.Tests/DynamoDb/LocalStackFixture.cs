using DotNet.Testcontainers.Containers;
using EventSourcingCqrs.TestInfrastructure;
using Xunit;

namespace EventSourcingCqrs.Infrastructure.Tests.DynamoDb;

// LocalStack backing DynamoDB for the contract suite. One container per class, handing out a
// fresh TABLE per fact, which is the relational fixtures' shape rather than KurrentDB's.
//
// The isolation unit is the table. KurrentFixture hands out a fresh container per fact because
// KurrentDB's $all feed is node-global and three core facts assert over the whole feed, so
// nothing smaller than a node isolates them. DynamoDB has no node-global feed: this adapter's
// global ordering is a log partition inside one table, the position counter is a row inside that
// same table, and every read the adapter issues names its own table. Two tables in one LocalStack
// share nothing, so a fresh table name gives a fresh feed and a fresh counter, exactly as a fresh
// PostgreSQL database does. That buys back the roughly 5.6s per fact Kurrent pays.

public sealed class LocalStackFixture : IAsyncLifetime
{
    private readonly IContainer _container = LocalStackContainer.Create();

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    public string ServiceUrl => LocalStackContainer.ServiceUrl(_container);

    // A table name no other fact uses. The fact's whole world is this table.
    public static string NewTableName() => "events_" + Guid.NewGuid().ToString("N");
}
