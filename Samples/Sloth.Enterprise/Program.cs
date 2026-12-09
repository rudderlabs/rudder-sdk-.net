using System;
using RudderStack;
using RudderStack.Utils;
using Sloth.Common;

namespace Sloth.Enterprise
{
    class Program
    {

        private const int UserJourneys = 5000;

        static void Main(string[] args)
        {
            var parentPath = Utilities.getParentPath(5, System.IO.Directory.GetCurrentDirectory());
            var filePath = parentPath + "\\.env";
            DotEnv.Load(filePath);
            var writeKey = Environment.GetEnvironmentVariable("WRITE_KEY");
            var dataPlaneUrl = Environment.GetEnvironmentVariable("DATA_PLANE_URL");

            if (string.IsNullOrWhiteSpace(writeKey)) throw new ArgumentException(nameof(writeKey));
            if (string.IsNullOrWhiteSpace(dataPlaneUrl)) throw new ArgumentException(nameof(dataPlaneUrl));

            OnExecute(writeKey, dataPlaneUrl);
        }

        private static void OnExecute(string writeKey, string dataPlaneUrl)
        {
            var config = new RudderConfig(dataPlaneUrl)
                .SetMaxQueueSize(100000)
                .SetMaxBatchSize(40);
            //.SetRequestCompression(true);

            RudderAnalytics.Initialize(writeKey, config);

            Logger.Handlers += Utils.LoggerOnHandlers;

            for (var i = 0; i < UserJourneys; i++)
            {
                Utils.DoJourney();
            }

            // sending all pendant messages
            RudderAnalytics.Client.Flush();

            Utils.PrintSummary();

            RudderAnalytics.Client.Dispose();
        }
    }
}
