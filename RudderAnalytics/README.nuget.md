# RudderAnalytics

The RudderStack .NET SDK sends events from your .NET application to [RudderStack](https://www.rudderstack.com/), which routes them to your warehouse and other tools.

## Install

```shell
dotnet add package RudderAnalytics
```

## Initialize the client

Use the write key and data plane URL from your RudderStack dashboard. `dataPlaneUrl` is required (there is no default host). Code that omits it does not compile. A `string` URL value that is `null`, blank, or not a valid `http://` or `https://` URL throws `ArgumentException` at setup.

```csharp
using RudderStack;

RudderAnalytics.Initialize(
    WRITE_KEY,
    new RudderConfig(dataPlaneUrl: DATA_PLANE_URL)
);
```

Subscribe to `RudderAnalytics.Client.Failed` to inspect failed sends (`APIException` carries `StatusCode`, `StatusText`, and `Reason`). The SDK never exits the process.

In queued mode, `Flush()` waits up to 45 seconds for delivery. A `Failed` handler for a retained event (`APIException.IsFinal == false`) can run after the call returns. Keep the client open for retries.

## Send events

```csharp
RudderAnalytics.Client.Track(
    "userId",
    "CTA Clicked",
    new Dictionary<string, object> { { "plan", "premium" } }
);
```

## Gzip

The SDK gzips requests by default since v2.0.0. Gzip needs rudder-server v1.4 or later; on older servers, events can fail. To turn it off:

```csharp
RudderAnalytics.Initialize(
    WRITE_KEY,
    new RudderConfig(dataPlaneUrl: DATA_PLANE_URL, gzip: false)
);
```

## Links

- [Documentation](https://www.rudderstack.com/docs/sources/event-streams/sdks/rudderstack-dotnet-sdk/)
- [Migration guide (v2 to v3)](https://github.com/rudderlabs/rudder-sdk-.net/blob/master/MIGRATION.md)
- [Source code and issues](https://github.com/rudderlabs/rudder-sdk-.net)
- [Changelog](https://github.com/rudderlabs/rudder-sdk-.net/blob/master/CHANGELOG.md)

Released under the MIT License.
