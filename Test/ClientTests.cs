using System;
using NUnit.Framework;

using System.Collections.Generic;

using RudderStack;
using RudderStack.Model;

namespace RudderStack.Test
{
    [TestFixture()]
    public class ClientTests
    {
        RudderClient client;

        [SetUp]
        public void Init()
        {
            client = new RudderClient("foo", "https://dataplane.test");
        }

        [Test()]
        public void TrackTest()
        {
            // verify it doesn't fail for a null options
            client.Screen("bar", "qaz", null, null);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("   ")]
        [TestCase("http://")]
        [TestCase("https://")]
        [TestCase("https:///")]
        [TestCase("///")]
        [TestCase("testHost.com")]
        [TestCase("ftp://dataplane.test")]
        [TestCase("https://dataplane.test/prefix?k=1")]
        [TestCase("https://dataplane.test/prefix#section")]
        public void ConfigRequiresNonEmptyDataPlaneUrl(string invalidUrl)
        {
            var ex = Assert.Throws<ArgumentException>(() => new RudderConfig(invalidUrl));
            Assert.IsTrue(ex.Message.Contains("dataPlaneUrl"));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("   ")]
        [TestCase("https://")]
        [TestCase("https:///")]
        [TestCase("testHost.com")]
        [TestCase("ftp://dataplane.test")]
        [TestCase("https://dataplane.test/prefix?k=1")]
        [TestCase("https://dataplane.test/prefix#section")]
        public void SetHostRejectsInvalidDataPlaneUrl(string invalidUrl)
        {
            var config = new RudderConfig("https://dataplane.test");
            var ex = Assert.Throws<ArgumentException>(() => config.SetHost(invalidUrl));
            Assert.IsTrue(ex.Message.Contains("dataPlaneUrl"));
        }

        [TestCase("https://dataplane.test", "https://dataplane.test/v1/batch")]
        [TestCase("https://dataplane.test/", "https://dataplane.test/v1/batch")]
        [TestCase("http://localhost:8080/prefix/", "http://localhost:8080/prefix/v1/batch")]
        public void ValidDataPlaneUrlProducesUsableBatchUri(string input, string expectedBatchUri)
        {
            var config = new RudderConfig(input);
            var batchUri = new Uri(config.GetHost() + "/v1/batch");
            Assert.AreEqual(expectedBatchUri, batchUri.ToString());
        }

        [Test()]
        public void ClientRejectsNullConfig()
        {
            var ex = Assert.Throws<ArgumentNullException>(() => new RudderClient("foo", (RudderConfig)null));
            Assert.IsTrue(ex.Message.Contains("dataPlaneUrl"));
        }
    }
}

