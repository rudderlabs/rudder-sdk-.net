# RudderAnalytics

The RudderStack .NET SDK sends events from your .NET application to [RudderStack](https://www.rudderstack.com/), which routes them to your warehouse and other tools.

## Install

```shell
dotnet add package RudderAnalytics
```

## Initialize the client

Use the write key and data plane URL from your RudderStack dashboard.

```csharp
using RudderStack;

RudderAnalytics.Initialize(
    WRITE_KEY,
    new RudderConfig(dataPlaneUrl: DATA_PLANE_URL)
);
```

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
- [Source code and issues](https://github.com/rudderlabs/rudder-sdk-.net)
- [Changelog](https://github.com/rudderlabs/rudder-sdk-.net/blob/master/CHANGELOG.md)

Released under the MIT License.
