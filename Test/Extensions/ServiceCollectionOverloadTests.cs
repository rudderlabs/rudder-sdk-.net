using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using RudderStack;
using RudderStack.Extensions;

namespace RudderAnalyticsConsumerCompileTests
{
    // Compile-level guard: a consumer that imports both RudderStack (optional DI project)
    // and RudderStack.Extensions (core package) must be able to call the two-string
    // overload without CS0121 and keep chaining registrations.
    [TestFixture]
    public class ServiceCollectionOverloadTests
    {
        private interface IMarker { }
        private class Marker : IMarker { }

        [Test]
        public void TwoStringRegistrationIsUnambiguousAndChainable()
        {
            var services = new ServiceCollection();
            services.AddAnalytics("writeKey", "https://dataplane.test").AddSingleton<IMarker, Marker>();

            var provider = services.BuildServiceProvider();
            var client = provider.GetRequiredService<IRudderAnalyticsClient>() as RudderClient;

            Assert.IsNotNull(client);
            Assert.AreEqual("writeKey", client.WriteKey);
            Assert.IsNotNull(provider.GetService<IMarker>());
        }

        [Test]
        public void ConfigurationCallbackRegistrationIsChainable()
        {
            var services = new ServiceCollection();
            services.AddAnalytics("writeKey", "https://dataplane.test", config => config.SetThreads(3))
                .AddSingleton<IMarker, Marker>();

            var provider = services.BuildServiceProvider();
            var client = provider.GetRequiredService<IRudderAnalyticsClient>() as RudderClient;

            Assert.AreEqual(3, client.Config.Threads);
            Assert.IsNotNull(provider.GetService<IMarker>());
        }

        [Test]
        public void ConfigRegistrationIsChainable()
        {
            var services = new ServiceCollection();
            services.AddAnalytics("writeKey", new RudderConfig("https://dataplane.test")).AddSingleton<IMarker, Marker>();

            var provider = services.BuildServiceProvider();

            Assert.IsNotNull(provider.GetService<IRudderAnalyticsClient>());
            Assert.IsNotNull(provider.GetService<IMarker>());
        }
    }
}
