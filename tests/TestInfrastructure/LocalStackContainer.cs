using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace EventSourcingCqrs.TestInfrastructure;

// ADR 0049 pins the community image. CI uses the same release with the
// Streams dependency installed ahead of time (docker/localstack/Dockerfile).
public static class LocalStackContainer
{
    private const string DefaultImage = "localstack/localstack:4.14.0";
    private const int Port = 4566;

    public static IContainer Create()
    {
        var image = Environment.GetEnvironmentVariable("ESRCQ_LOCALSTACK_IMAGE");
        return new ContainerBuilder(string.IsNullOrWhiteSpace(image) ? DefaultImage : image)
            .WithPortBinding(Port, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilContainerIsHealthy())
            .Build();
    }

    public static string ServiceUrl(IContainer container)
        => $"http://{container.Hostname}:{container.GetMappedPublicPort(Port)}";
}
