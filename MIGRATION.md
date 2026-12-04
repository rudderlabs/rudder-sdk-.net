# Migrating from RudderStack .NET SDK 2.x to 3.0

RudderStack .NET SDK `v3.0.0` requires an explicit data plane URL, enriches failed-send exceptions with the HTTP status code, status text, and server or transport reason, and sets a 45-second foreground deadline for a queued `Flush()`.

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

### Dependency injection with a configuration callback

The separate `Analytics.Extensions.Microsoft.DependencyInjection` package exposes its extension method in the `RudderStack` namespace. Pass the data plane URL before the callback when upgrading.

```csharp
using RudderStack;

// 2.x
services.AddAnalytics(writeKey, config => config.SetTimeout(timeout));

// 3.0
services.AddAnalytics(writeKey, dataPlaneUrl, config => config.SetTimeout(timeout));
```

---

## 2. Failed-Send Reporting (`Failed` Event & `APIException`)

Subscribe to `client.Failed` to inspect delivery failures. The SDK never exits the process or modifies the application's exit code.

In 3.0, `APIException` includes structured properties alongside `Code` and a formatted `Message`:

| Property | Meaning |
| --- | --- |
| `Kind` / `IsFinal` | `Retrying` and `false` mean the client retains the event. `Terminal` and `RetryExhausted` are final. Only final failures increment `Statistics.Failed`. |
| `StatusCode` / `StatusText` | HTTP status and reason phrase for the latest failed attempt. A failure before headers has code `0` and empty text. |
| `ServerMessage` | Detail from the first 64 KiB of the response body. The SDK uses the first nonblank JSON `error` or `message` value, then falls back to the response text. An empty or unreadable body can leave this field empty. |
| `Reason` | Server detail for an HTTP response. Before headers, the transport exception supplies the reason when available. |
| `InnerException` | Local transport or body-read exception when available. On .NET Framework 3.5, the transport can also supply a `WebException` for a received HTTP error. |
| `RetryReason` | Machine-readable classification, such as `server-408`, `client-timeout`, or `invalid-write-key`. |
| `Attempts` / `Elapsed` | Total HTTP attempts started and elapsed time since the first attempt, including time between flushes. |

```csharp
using RudderStack;
using RudderStack.Exception;

client.Failed += (action, exception) =>
{
    if (exception is APIException apiEx)
    {
        Console.Error.WriteLine(
            $"{action.MessageId} {apiEx.Kind} after {apiEx.Attempts} attempts: {apiEx.StatusCode} {apiEx.Reason}"
        );
    }
};
```

---

## 3. Bounded `Flush()` Behavior

In queued mode (`async: true`, the default), each call to `Flush()` or `FlushAsync()` has one 45-second deadline across batches, requests, retry delays, and workers. A flush can return earlier when delivery completes or all pending retries are due at or after its deadline. An application handler can remain blocked after the foreground deadline. The flush returns while the handler continues on a worker.

The first delivery attempt starts a separate elapsed-time budget for the batch. The default is five minutes and at most ten HTTP attempts, including the first. For example, `SetMaxRetryTime(TimeSpan.FromMinutes(2))` allows two minutes across foreground and background attempts. Each queued flush still has its own 45-second wait. In direct mode (`async: false`), `SetMaxRetryTime` controls the existing backoff limit and there is no retry queue.

Transport failures, HTTP `408`, `429`, and `5xx` responses can retry with the same event IDs. A valid `Retry-After` value in seconds sets a minimum delay. The request timeout and remaining delivery budgets limit each attempt, including the error-body read. A received `2xx` completes delivery. A stalled error body preserves the HTTP status when the runtime exposes the headers.

On `HttpClient` targets, the SDK requests response headers first and reads up to 64 KiB from the error stream. On .NET Framework 3.5, it reads the same prefix through `HttpWebRequest`. Some Mono versions buffer an error response before exposing its headers. The SDK disables that buffering when the runtime supports it. If the runtime withholds the status until a read fails, the SDK can report only the transport failure.

Before returning, a flush queues a `Failed` notification for each retained batch with a known failure. Its handler receives `Kind == DeliveryFailureKind.Retrying` and `IsFinal == false` and can run after the flush returns. Overlapping notifications for the same attempt and failure share one callback per event. The SDK delivers the batch’s final outcome after its queued retry notifications finish.

Keep the client alive so the background timer can retry. Resubmitting the event can duplicate delivery. A terminal HTTP rejection produces one final `Terminal` report per event. Exhausting either retry budget produces one final `RetryExhausted` report per event. Successful recovery raises `Succeeded`.

`Dispose()` stops the timer and cancels the flush loop. An in-flight send can finish. Disposal does not drain queued events or emit a final report for each retained event.
