<p align="center">
  <a href="https://rudderstack.com/">
    <picture>
      <source media="(prefers-color-scheme: dark)" srcset="https://cdn.rudderlabs.com/brand/logo_watermark_dark.png">
      <img alt="RudderStack" width="512" src="https://cdn.rudderlabs.com/brand/logo_watermark_light.png">
    </picture>
  </a>
</p>

# What is RudderStack?

[![Ask DeepWiki](https://deepwiki.com/badge.svg)](https://deepwiki.com/rudderlabs/rudder-sdk-.net)

[RudderStack](https://rudderstack.com/) is a **customer data pipeline** tool for collecting, routing and processing data from your websites, apps, cloud tools, and data warehouse.

More information on RudderStack can be found [here](https://github.com/rudderlabs/rudder-server).

Released under the MIT License.

### Latest Version

<!-- x-release-please-start-version -->
`2.0.3`
<!-- x-release-please-end -->

## Getting Started with .NET SDK

Install `RudderAnalytics` using `NuGet`
<!-- x-release-please-start-version -->
```
Install-Package RudderAnalytics -Version 2.0.3
```
<!-- x-release-please-end -->

## Migrating to v3

See [MIGRATION.md](./MIGRATION.md) for breaking changes in `v3.0.0`, including the required `dataPlaneUrl`, enriched `APIException` details on `Failed`, and bounded `Flush()` behavior.

## Migrating from v1 to v2

The Gzip feature is enabled by default in the .NET SDK from version `2.0.0`. Refer to [Gzipping requests](#gzipping-requests) section for more details.

## Initialize the ```Client```

`dataPlaneUrl` is required (there is no default host). Code that omits it does not compile. A `string` URL value that is `null`, blank, or not a valid `http://` or `https://` URL throws `ArgumentException` at setup.

```csharp
using RudderStack;

RudderAnalytics.Initialize(
    WRITE_KEY,
    new RudderConfig(dataPlaneUrl: DATA_PLANE_URL)
);
```

Subscribe to `RudderAnalytics.Client.Failed` to inspect the HTTP status and reason. When `APIException.IsFinal` is false, the SDK retains the event for retry. A queued `Flush()` waits up to 45 seconds for delivery. It queues retained-failure notifications before returning. Your `Failed` handler can run after the call returns. Keep the client open for background delivery. See the [migration guide](./MIGRATION.md) for retry limits and final outcomes.

## Gzipping requests


> The Gzip feature is enabled by default in the .NET SDK from version `2.0.0`.


The .NET SDK automatically gzips requests. However, you can disable this by setting the `gzip` parameter of `RudderConfig` to `false` while initializing the SDK, as shown:

```csharp
using RudderStack;

RudderAnalytics.Initialize(
    WRITE_KEY,
    new RudderConfig(dataPlaneUrl: DATA_PLANE_URL, gzip: false)
);
```

> Gzip requires <a href="https://github.com/rudderlabs/rudder-server">rudder-server</a> <strong>v1.4 or higher</strong>. Otherwise, your events might fail.


## Send Events

```
RudderAnalytics.Client.Track(
    "userId",
    "CTA Clicked",
    new Dictionary<string, object> { {"plan", "premium"}, }
);
```

## Setup .env for running the sample apps

- Make a copy of sample.env in the root folder and replace DUPLICATE_WRITE_KEY and DUPLICATE_DATA_PLANE with the actual values from your dashboard.


## Setup Husky for Pre-Commit Hooks

- [Husky.Net](https://alirezanet.github.io/Husky.Net/) is used to run pre-commit hooks, which would format all the C# code in the staging section. In order to run these hooks you need to setup Husky.Net using the instructions [here](https://alirezanet.github.io/Husky.Net/guide/getting-started.html#installation)


## Contact Us

If you come across any issues while configuring or using this integration, please feel free to start a conversation on our [Slack](https://resources.rudderstack.com/join-rudderstack-slack) channel. We will be happy to help you.
