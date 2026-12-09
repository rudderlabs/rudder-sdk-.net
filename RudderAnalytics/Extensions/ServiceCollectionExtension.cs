#if NETSTANDARD2_0 || NET461 || NET5_0
using System;
using Microsoft.Extensions.DependencyInjection;
#endif

namespace RudderStack.Extensions
{
    public static class ServiceCollectionExtension
    {
#if NETSTANDARD2_0 || NET461 || NET5_0
        public static IServiceCollection AddAnalytics(this IServiceCollection services, string writeKey, string dataPlaneUrl)
        {
            return AddAnalytics(services, writeKey, new RudderConfig(dataPlaneUrl));
        }

        public static IServiceCollection AddAnalytics(this IServiceCollection services, string writeKey, RudderConfig config)
        {
            if (config == null)
            {
                throw new ArgumentNullException(nameof(config), "Please supply a valid RudderConfig with a dataPlaneUrl to initialize.");
            }

            var client = new RudderClient(writeKey, config);
            services.AddSingleton<IRudderAnalyticsClient>(client);
            return services;
        }
#endif
    }
}
