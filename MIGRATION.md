# Migrating from RudderStack .NET SDK 2.x to 3.0

RudderStack .NET SDK `v3.0.0` requires an explicit data plane URL, enriches failed-send exceptions with the HTTP status code, status text, and server or transport reason, and bounds `Flush()` to one retry cycle when delivery fails.

For general usage, see [README.md](./README.md).

---

## 1. Required `dataPlaneUrl`

In 2.x, `RudderConfig` defaulted `dataPlaneUrl` to `https://hosted.rudderlabs.com`, and one-argument helpers such as `new RudderClient(writeKey)`, `RudderAnalytics.Initialize(writeKey)`, and `services.AddAnalytics(writeKey)` relied on that default.

In 3.0, there is **no default data plane URL**:

- `new RudderConfig(dataPlaneUrl)` requires a non-empty `dataPlaneUrl` with a host and throws `ArgumentException` naming `dataPlaneUrl` when missing, blank, or scheme-only.
- `RudderConfig.SetHost(host)` validates the value with the same rule and throws `ArgumentException` when blank or scheme-only.
- `new RudderClient(writeKey)` is replaced by `new RudderClient(writeKey, dataPlaneUrl)` (and `new RudderClient(writeKey, config)` throws `ArgumentNullException` when `config` is `null`).
- `RudderAnalytics.Initialize(writeKey)` is replaced by `RudderAnalytics.Initialize(writeKey, dataPlaneUrl)` (alongside `RudderAnalytics.Initialize(writeKey, config)`).
- DI extensions `AddAnalytics(...)` now require either `dataPlaneUrl` or a non-null `RudderConfig`.

### Before (2.x)

```csharp
using RudderStack;

RudderAnalytics.Initialize("YOUR_WRITE_KEY");
var client = new RudderClient("YOUR_WRITE_KEY", new RudderConfig());
services.AddAnalytics("YOUR_WRITE_KEY");
```

### After (3.0)

```csharp
using RudderStack;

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

- Each batch retry cycle is bounded under one minute by default (45 seconds unless overridden via `maxRetryTime`).
- When a batch fails after exhausting its retry cycle during `Flush()` / `FlushAsync()`, `Flush()` reports the error through `Failed` and returns control instead of blocking across every remaining queued batch; remaining queued batches continue on the background flush timer.
- When delivery succeeds, `Flush()` drains all queued batches as before.
