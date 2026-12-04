# Migrating from RudderStack .NET SDK 2.x to 3.0

RudderStack .NET SDK `v3.0.0` requires an explicit data plane URL, enriches failed-send exceptions with the HTTP status code, status text, and server or transport reason, and bounds `Flush()` to one retry cycle when delivery fails.

For general usage, see [README.md](./README.md).

---

## 1. Required `dataPlaneUrl`

In 2.x, `RudderConfig` defaulted `dataPlaneUrl` to `https://hosted.rudderlabs.com`, and one-argument helpers such as `new RudderClient(writeKey)`, `RudderAnalytics.Initialize(writeKey)`, and `services.AddAnalytics(writeKey)` relied on that default.

In 3.0, there is **no default data plane URL**. A missing URL fails in one of two ways:

- **Compile error when you omit the argument.** The one-argument forms no longer exist, so `new RudderConfig()`, `new RudderClient(writeKey)`, `RudderAnalytics.Initialize(writeKey)`, and `services.AddAnalytics(writeKey)` do not compile. Pass the data plane URL:
  - `new RudderConfig(dataPlaneUrl)`
  - `new RudderClient(writeKey, dataPlaneUrl)` or `new RudderClient(writeKey, config)`
  - `RudderAnalytics.Initialize(writeKey, dataPlaneUrl)` or `RudderAnalytics.Initialize(writeKey, config)`
  - `services.AddAnalytics(writeKey, dataPlaneUrl)` or `services.AddAnalytics(writeKey, config)`
- **Compile error for a bare `null` argument.** `new RudderClient(writeKey, null)`, `RudderAnalytics.Initialize(writeKey, null)`, and `services.AddAnalytics(writeKey, null)` fail with `CS0121`, because the call matches both the `string` and the `RudderConfig` overload.
- **`ArgumentException` at setup when a URL value is not usable.** `new RudderConfig(dataPlaneUrl)`, `RudderConfig.SetHost(host)`, and the helpers above throw `ArgumentException` naming `dataPlaneUrl` when a `string` URL value (for example, a variable read from configuration) is:
  - `null`, empty, or blank
  - missing a scheme, scheme-only, not `http://` or `https://`, or without a host
  - a URL with query parameters (`?key=value`) or a fragment (`#section`)
- Passing a `null` `RudderConfig` to `new RudderClient(writeKey, config)`, `RudderAnalytics.Initialize(writeKey, config)`, or `services.AddAnalytics(writeKey, config)` throws `ArgumentNullException`.
- `services.AddAnalytics(...)` from `RudderStack.Extensions` now returns `IServiceCollection`, so you can chain registrations. It returned `void` in 2.x.
- **Precompiled integrations / class libraries:** In C#, optional parameter defaults are compiled into the calling assembly. Any precompiled library built against v2 that invoked `new RudderConfig()` with the default parameter keeps embedding `https://hosted.rudderlabs.com` even if the host application upgrades the SDK package. Libraries that called the v2 `AddAnalytics(...)` overloads fail at run time with `MissingMethodException`. Update and rebuild those libraries against v3 with an explicit `dataPlaneUrl`.

### Before (2.x)

```csharp
using RudderStack;
using RudderStack.Extensions; // From the RudderAnalytics NuGet package

RudderAnalytics.Initialize("YOUR_WRITE_KEY");
var client = new RudderClient("YOUR_WRITE_KEY", new RudderConfig());
services.AddAnalytics("YOUR_WRITE_KEY");
```

### After (3.0)

```csharp
using RudderStack;
using RudderStack.Extensions; // From the RudderAnalytics NuGet package

RudderAnalytics.Initialize("YOUR_WRITE_KEY", "https://your-dataplane-url.example");
var client = new RudderClient(
    "YOUR_WRITE_KEY",
    new RudderConfig(dataPlaneUrl: "https://your-dataplane-url.example")
);
services.AddAnalytics("YOUR_WRITE_KEY", "https://your-dataplane-url.example");
```

---

## 2. Failed-Send Reporting (`Failed` Event & `APIException`)

Subscribe to `client.Failed` to inspect delivery failures. The SDK never exits the process or modifies the application's exit code.

In 3.0, `APIException` includes structured properties alongside `Code` and a formatted `Message`:

- `StatusCode` (`int`): HTTP status code (or `0` for network/timeout transport failures).
- `StatusText` (`string`): HTTP status reason phrase (for example, `Unauthorized`).
- `Reason` (`string`): server reason extracted from JSON (`error` / `message`) or raw response text, or the transport exception message when unreachable.
- `InnerException`: underlying transport exception when the failure occurred before receiving an HTTP response.

```csharp
using RudderStack;
using RudderStack.Exception;

client.Failed += (action, exception) =>
{
    if (exception is APIException apiEx)
    {
        Console.Error.WriteLine(
            $"Failed to send {action.MessageId}: {apiEx.StatusCode} {apiEx.StatusText} - {apiEx.Reason}"
        );
    }
};
```

---

## 3. Bounded `Flush()` Behavior

- In asynchronous mode (`async: true`, the default), each foreground `Flush()` / `FlushAsync()` shares a single 45-second deadline across active HTTP requests, response body reads, retry delays, and worker waits (staying under one minute).
- Each HTTP attempt has one time limit: the request timeout (`RudderConfig.SetTimeout`), or the remaining cycle time when that is shorter. The limit covers the wait for headers and the response body read. The SDK classifies a failure from the status that arrives with the headers, so a slow or stalled body does not change a `401` into a retry, and a `2xx` is not sent again.
- Each batch has its own retry counter, so concurrent flushes do not use up each other's retries.
- When a batch hits a retryable failure (`429`, `5xx`, or transport timeout/error) and exhausts the flush cycle, `Flush()` / `FlushAsync()` reports the failure through `Failed`, retains that batch in the retry queue, and returns control so the background flush timer retries it while fresh queued batches still get a turn on subsequent timer ticks.
- Permanent HTTP failures (such as `400` or `401`) are reported through `Failed` and are not re-queued; remaining queued batches continue on the background flush timer.
- Even when attempted batches succeed, a foreground `Flush()` can return with remaining events still queued if the 45-second foreground deadline expires. Keep the client alive (do not dispose it immediately) if you want the asynchronous background timer to drain remaining queued or retained batches.
