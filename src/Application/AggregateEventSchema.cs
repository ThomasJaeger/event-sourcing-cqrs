using EventSourcingCqrs.Domain.Abstractions;
using EventSourcingCqrs.Domain.Access;
using EventSourcingCqrs.Domain.Billing;
using EventSourcingCqrs.Domain.Fulfillment;
using EventSourcingCqrs.Domain.Sales;
using EventSourcingCqrs.Domain.Sales.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EventSourcingCqrs.Application;

// Chapter 11. The same upcaster chain determines both the version stamped on
// append and the interpretation on replay. Hosts choose their own adapters
// and process-manager registries independently of this aggregate schema.
public static class AggregateEventSchema
{
    public static IServiceCollection AddAggregateEventSchema(this IServiceCollection services)
    {
        services.AddSalesEventSchema();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IEventTypeProvider, FulfillmentEventTypeProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IEventTypeProvider, BillingEventTypeProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IEventTypeProvider, AccessEventTypeProvider>());
        return services;
    }

    // The standalone Chapter 18 demo only stores Sales events.
    public static IServiceCollection AddSalesEventSchema(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IEventTypeProvider, SalesEventTypeProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IEventUpcaster, OrderDraftedV1ToV2>());
        return services;
    }
}
