using System;
using RudderStack;
using Microsoft.Extensions.DependencyInjection;

namespace RudderStack
{
    public static class ServiceCollectionExtensions
    {
        // One overload with an optional configuration callback. When callers also import
        // RudderStack.Extensions, the two-string call binds to that exact overload instead
        // of being ambiguous (CS0121). Both overloads return IServiceCollection for chaining.
        public static IServiceCollection AddAnalytics(this IServiceCollection services, string writeKey, string dataPlaneUrl,
            Action<RudderConfig> configuration = null)
        {
            var config = new RudderConfig(dataPlaneUrl);
            configuration?.Invoke(config);

            var client = new RudderClient(writeKey, config);
            services.AddSingleton<IRudderAnalyticsClient>(client);
            return services;
        }
    }
}
