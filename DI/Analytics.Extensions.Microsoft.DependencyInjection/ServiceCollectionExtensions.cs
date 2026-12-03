using System;
using RudderStack;
using Microsoft.Extensions.DependencyInjection;

namespace RudderStack
{
    public static class ServiceCollectionExtensions
    {
        public static IServiceCollection AddAnalytics(this IServiceCollection services, string writeKey, string dataPlaneUrl) =>
            AddAnalytics(services, writeKey, dataPlaneUrl, null);

        public static IServiceCollection AddAnalytics(this IServiceCollection services, string writeKey, string dataPlaneUrl,
            Action<RudderConfig> configuration)
        {
            var config = new RudderConfig(dataPlaneUrl);
            configuration?.Invoke(config);

            var client = new RudderClient(writeKey, config);
            services.AddSingleton<IRudderAnalyticsClient>(client);
            return services;
        }
    }
}
