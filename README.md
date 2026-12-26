# HXR.Extensions.Configuration.LaunchDarkly

Use LaunchDarkly flags as a .NET configuration source. 

Chosen flags are written to the configuration system as ordinary keys, so they can be read by `IOptions<T>` and `IOptionsMonitor<T>`. The provider watches for changes and updates the configuration automatically.

Supports .NET 10 and .NET 11 with the LaunchDarkly server-side SDK.

## Quick start

```csharp
var client = new LdClient(builder.Configuration["LaunchDarkly:SdkKey"]);

builder.Configuration.AddLaunchDarkly(
    client,
    source => source
        .AddJsonFlag<CheckoutOptions>("checkout-options", sectionPrefix: "Checkout")
        .AddBoolFlag("enable-express", configKey: "Checkout:Express")
        .AddIntFlag("page-size", configKey: "Search:PageSize", defaultValue: 25),
    Context.Builder(ContextKind.Of("service"), "storefront"),
    loggerFactory);

builder.Services.AddLaunchDarklyOptions<CheckoutOptions>(builder.Configuration);
```

Inject `IOptionsMonitor<CheckoutOptions>` to read current values. 

The `LdClient` is owned by the caller, and must be initialised before the configuration source is added to ensure configurations driven by flags are available at startup. The client must be disposed when the application shuts down by calling `client.Close()`.

To try it without an account, run `dotnet run --project samples/Sample.Web` from the repository. It uses in-memory flags. To run it with a LaunchDarkly Relay Proxy instance, see [Running the sample with Aspire](#running-the-sample-with-aspire).

## Registering flags

| Method | Accepts | Writes to |
|---|---|---|
| `AddBoolFlag` | boolean | `configKey`, or the flag key |
| `AddIntFlag` | whole number in `int` range | `configKey`, or the flag key |
| `AddDoubleFlag` | any number | `configKey`, or the flag key |
| `AddStringFlag` | string | `configKey`, or the flag key |
| `AddJsonFlag<T>` | JSON object or array | keys beneath `sectionPrefix`, or the flag key; `""` means the root |

Numbers are written with the invariant culture, so they are safe in any locale. If two registrations write the same key, the later one wins and a warning is logged.

### Defaults

Bool, int, double and string flags use `defaultValue` when a flag is missing, switched off without an off variation, or has the wrong type.

Some failures keep the previous value instead, and the default is used only if no value has been accepted yet:
- **The flag can't be evaluated:** the client isn't ready, the flag is malformed, or a persistent store is down (in daemon mode, for example). A warning is logged, and configuration holds steady during an outage.
- **A [custom validator](#custom-validation) rejects the value.**

The same applies to JSON and adopted flags.

- **Give a default** when the fallback should override other sources.
- **Leave it out** to write nothing, so `appsettings.json` or the default in your options class applies.

### JSON flags

The value is deserialised to `T` and checked against its data annotations, including nested objects and collections. If either step fails, the error is logged, the previous values stay, and no change notification is raised.

- Only properties present in the JSON are written, so a partial value can be layered over `appsettings.json`.
- By default the value must be complete: one that omits a `[Required]` property is rejected, even if `appsettings.json` supplies it. See [Partial values](#partial-values) to change this.
- Properties that `T` does not define are ignored.
- `[JsonPropertyName]`, naming policies and `[ConfigurationKeyName]` are respected.
- Pass `jsonOptions` to control deserialisation. The default is `JsonSerializerDefaults.Web`.

### Partial values

To keep most settings in `appsettings.json` and override only some from a flag, use `JsonFlagValidation.Partial`:

```csharp
.AddJsonFlag<CheckoutOptions>("checkout-overrides", sectionPrefix: "Checkout",
    validation: JsonFlagValidation.Partial)
```

| `validation` | Missing required properties | Annotations on supplied properties | Whole-object checks |
|---|---|---|---|
| `Full` (default) | Rejected | Checked | Checked |
| `Partial` | Allowed | Checked | Skipped |
| `None` | Allowed | Skipped | Skipped |

"Required" covers `[Required]`, `[JsonRequired]` and the C# `required` keyword. Whole-object checks are `IValidatableObject` and attributes on the type. In every mode, a value that does not deserialise to `T` is rejected.

With `Partial` or `None`, check the combined result too:

```csharp
builder.Services
    .AddLaunchDarklyOptions<CheckoutOptions>(builder.Configuration)
    .ValidateDataAnnotations()
    .ValidateOnStart();
```

Outside ASP.NET Core, `ValidateDataAnnotations()` needs the `Microsoft.Extensions.Options.DataAnnotations` package.

- **A failed combined check does not keep the previous values.** By then the flag has been applied, so reading the options throws `OptionsValidationException` until the configuration is valid again.
- **Arrays merge by position.** If `appsettings.json` lists three items and the flag supplies one, the flag replaces the first and the other two remain. This is how .NET configuration layers arrays.
- **An explicit `null` counts as supplied.** It is written to configuration, and is rejected by `[Required]` in `Partial` mode.

### Custom validation

For rules that annotations can't express, such as checks across properties, pass a validator. It runs before anything is written. A rejected value is logged, the previous values stay, and no change notification is raised, as with a failed annotation check.

```csharp
.AddJsonFlag<RateLimitOptions>("rate-limits", sectionPrefix: "RateLimits",
    validate: value => value.Burst >= value.Limit ? null : "Burst must be at least Limit.")

// Or reuse a validator class that is also registered with the options system:
.AddJsonFlag<RateLimitOptions>("rate-limits", new RateLimitOptionsValidator(), sectionPrefix: "RateLimits")
```

- **Return null to accept** a value, or a message to reject it. A validator that throws also rejects the value.
- **An `IValidateOptions<T>`** is called with a null name. `Fail` rejects; `Skip` and `Success` accept.
- **It runs after annotation checks,** and only if they pass. With `JsonFlagValidation.None` it is the only check.
- **It sees only the flag's value,** not the section combined with other sources, as with `Partial`.
- **You construct it yourself,** because configuration is built before the service container exists.

Int, double and string flags take a validator too:

```csharp
.AddIntFlag("max-connections", configKey: "Database:MaxConnections", defaultValue: 20,
    validate: value => value is >= 1 and <= 500 ? null : "Must be between 1 and 500.")
```

A rejected value keeps the previous one. If no value has been accepted yet, `defaultValue` is written, or nothing when there is no default. `defaultValue` itself is not validated.

## Registering options classes

`AddLaunchDarklyOptions<T>` binds an options class to the section its JSON flag already uses, so the section name is written only once:

```csharp
builder.Services
    .AddLaunchDarklyOptions<CheckoutOptions>(builder.Configuration)
    .Validate(options => options.MaxItems > 0);   // optional; returns the standard OptionsBuilder<T>
```

Call it after `AddLaunchDarkly`, with the same `builder.Configuration`. It throws at startup if no JSON flag uses the type.

When several flags share a type, choose each by flag key and give the options a name:

```csharp
builder.Services.AddLaunchDarklyOptions<StoreOptions>(builder.Configuration, flagKey: "store-au", name: "au");
builder.Services.AddLaunchDarklyOptions<StoreOptions>(builder.Configuration, flagKey: "store-nz", name: "nz");
```

This method is optional. The usual approach works too, and is the one to use for bool, int, double, string and adopted flags:

```csharp
builder.Services.Configure<CheckoutOptions>(builder.Configuration.GetSection("Checkout"));
```

Use one approach or the other for a given type. Binding a section twice duplicates items in list properties.

## Adopting flags by prefix

`AdoptFlags` exposes every flag with a given prefix, including flags created while the application is running:

```csharp
source.AdoptFlags("config-");
```

| Flag | Configuration |
|---|---|
| `config-Greeting` = `"hi"` | `Greeting` = `hi` |
| `config-Payments__Retry__Count` = `3` | `Payments:Retry:Count` = `3` |
| `config-Payments` = `{"Retry":{"Count":3}}` | `Payments:Retry:Count` = `3` |

- Names must match your options properties, ignoring case. `config-Payments__max-retries` does not bind to `MaxRetries`.
- Adopted flags have no defaults or payload validation. Register a flag explicitly when you need those. Explicit registrations always take precedence.
- Deleting or archiving a flag, or turning it off with no off variation, removes its keys.

> **Security:** anyone who can edit a matching flag can change the configuration it maps to, including settings such as connection strings. Limit what can be written with `sectionPrefix` or `filter`:
>
> ```csharp
> source.AdoptFlags("config-", sectionPrefix: "Remote");
> source.AdoptFlags("config-", filter: key => key.StartsWith("config-Banner"));
> ```

## Daemon mode: refreshing on an interval

In daemon mode the SDK reads flags straight from a persistent store, such as Redis or Valkey, that something else writes (`Components.ExternalUpdatesOnly`). The SDK can't tell when the store changes, so it raises no change events and the provider would never update. `RefreshEvery` re-evaluates every flag on a timer instead:

```csharp
using var client = new LdClient(LdConfiguration.Builder(sdkKey)
    .DataSource(Components.ExternalUpdatesOnly)
    .DataStore(Components.PersistentDataStore(Redis.DataStore()) // LaunchDarkly.ServerSdk.Redis
        .CacheTime(TimeSpan.FromSeconds(30)))
    .Build());

builder.Configuration.AddLaunchDarkly(client, source => source
    .RefreshEvery(TimeSpan.FromSeconds(30))
    .AddJsonFlag<RateLimitOptions>("rate-limits", sectionPrefix: "RateLimits"));
```

> **Use it only in daemon mode.** With streaming, polling or a Relay Proxy, the SDK's flag data changes only when the data source applies an update, and every update raises a change event that the provider already handles. A timer there only repeats evaluations whose results can't have changed. If a change event arrives while an interval is set, the provider logs a warning saying so, once.

- **How quickly changes arrive:** within the interval plus the store's cache time (`CacheTime`). An interval much shorter than the cache time mostly re-reads the cache, so set the interval to about the same length as the cache time.
- **Cost:** each tick evaluates every registered flag, and lists the flags of each `AdoptFlags` rule. Evaluations within the cache time are served from memory; the rest read the store.
- **Reloads:** a reload is raised only when a value changed. Flag versions don't matter, because values are compared directly.
- **Store outages:** flags that can't be read keep their previous values. The problem is logged once per flag, and recovery once, not on every tick.
- **Timing:** the first refresh comes one interval after loading, a tick is skipped while the previous one is still running, and the timer stops when the configuration is disposed. Intervals run from 1 second to 49 days. Pass a `TimeProvider` to control the timer in tests.

## Contexts

| Default context | Flag context | Evaluated with |
|---|---|---|
| none | none | A generated anonymous context, shared by all flags until the process restarts |
| set | none | The default context |
| none | set | The flag's context |
| set | set | Both, as a multi-context |

If both contexts have the same kind, they are merged into one. The flag's key and attributes win, and an attribute marked private on either side stays private.

Configuration is shared by the whole process. Use contexts that describe the application, service or environment, not the user making a request.

## Things to know

- **Reload notifications are broad.** .NET can notify every options type bound to the same configuration, not only the one whose flag changed.
- **Flag validation covers one flag's value only.** This includes custom validators. If other sources can also set the section, validate the options as well, for example with `ValidateDataAnnotations()` or the same `IValidateOptions<T>`.
- **Large integers lose precision.** The SDK stores numbers as doubles, so send integers beyond 2^53 as strings.
- **Previous JSON values belong to a provider instance.** Changing the sources of a `ConfigurationManager` can rebuild providers and discard them.
- **A problem with a flag is logged once while it lasts.** A rejected value, a missing flag or an evaluation error is logged again only when the problem changes, or after the flag has been applied in between. When a flag that had a problem is applied again, that is logged at Information level.
- **`RefreshEvery` is for daemon mode only.** See [Daemon mode](#daemon-mode-refreshing-on-an-interval).
- **Flag values are not written by the provider's own log messages.** Exceptions and validation messages from your types are logged as they are.

## Running the sample with Aspire

`samples/Sample.AppHost` runs the sample web app with a local LaunchDarkly Relay Proxy. It needs Docker and the [Aspire CLI](https://aspire.dev), but no LaunchDarkly account by default:

```sh
dotnet run --project samples/Sample.AppHost
```

Open the dashboard link it prints, then edit `samples/Sample.AppHost/flags.json`. The sample updates within about a second. `flagValues` holds simple values; `flags` and `segments` accept full definitions with targeting.

The Aspire CLI runs one copy of an AppHost at a time. Starting it stops any other running copy, including one started by the integration tests, so do not run both together.

Choose where flags come from with `--LaunchDarkly:Mode=<mode>`:

| Mode | Flags come from | Needs |
|---|---|---|
| `Offline` (default) | `flags.json`, through relay | Docker |
| `Relay` | LaunchDarkly, through relay | Docker, SDK key |
| `Direct` | LaunchDarkly | SDK key |

Aspire asks for the SDK key in the dashboard. To store it instead, set the environment variable `Parameters__launchdarkly-sdk-key`. If your shell does not allow hyphens in variable names, use `env 'Parameters__launchdarkly-sdk-key=...' dotnet run ...`.

To serve an offline archive downloaded from LaunchDarkly, pass `--Offline:ArchivePath=<file>` and use that environment's SDK key.

## Tests

`dotnet test` runs unit tests and integration tests. The integration tests start the Aspire app with an offline relay and change flags while it runs. Without Docker they are skipped, unless `CI=true`, when they fail.

To run the same scenarios against real LaunchDarkly, both directly and through relay, set:

| Variable | Value |
|---|---|
| `LD_TEST_SDK_KEY` | Server-side SDK key for the environment to connect to |
| `LD_TEST_API_TOKEN` | API access token that can create, update and delete flags |
| `LD_TEST_PROJECT` | Key of the project containing that environment |

> **Use a project set aside for testing.** Live tests create temporary flags, which appear in every environment of the project. Their keys start with `cfgtest-` and they are tagged `cfgtest-temporary`. They are deleted at the end of the run, and the next run removes any more than a day old that an interrupted run left behind.


## Licence

[MIT](https://licenses.nuget.org/MIT)
