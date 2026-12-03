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
        [TestCase("///")]
        public void ConfigRequiresNonEmptyDataPlaneUrl(string invalidUrl)
        {
            var ex = Assert.Throws<ArgumentException>(() => new RudderConfig(invalidUrl));
            Assert.IsTrue(ex.Message.Contains("dataPlaneUrl"));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("   ")]
        [TestCase("https://")]
        public void SetHostRejectsInvalidDataPlaneUrl(string invalidUrl)
        {
            var config = new RudderConfig("https://dataplane.test");
            var ex = Assert.Throws<ArgumentException>(() => config.SetHost(invalidUrl));
            Assert.IsTrue(ex.Message.Contains("dataPlaneUrl"));
        }

        [Test()]
        public void ClientRejectsNullConfig()
        {
            var ex = Assert.Throws<ArgumentNullException>(() => new RudderClient("foo", (RudderConfig)null));
            Assert.IsTrue(ex.Message.Contains("dataPlaneUrl"));
        }
    }
}

