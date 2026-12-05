# Standardizing microservice health checks: a contract for people and Kubernetes

## Building many services, but only one operational model

When I was building and operating roughly ten microservices hosted on Kubernetes, I wanted each new
service to introduce new business behavior, not a new set of operational rules.
A developer moving between services should know where to find health information,
what a failed check means, and what Kubernetes will do next.

Initially, I developed a custom health model. Later, I refactored that model around
ASP.NET Core Health Checks. The goal was not simply to replace some code with a
framework. It was to make our expectations explicit: consistent endpoints,
consistent dependency classification, and consistent diagnostic responses.

This article describes that engineering approach. The examples use the fictional
service name `myservice`; they illustrate a pattern rather than a policy followed
by every service or engineering team.

## Five endpoints, three Kubernetes decisions

"Is this service healthy?" sounds like a single question. In practice, it combines
several questions that require different actions.

Kubernetes has three lifecycle probe types: **startup**, **liveness**, and
**readiness**. Our application contract exposes five HTTP endpoints:

| Endpoint | Question | Checks selected | Consequence when used as the matching Kubernetes probe |
| --- | --- | --- | --- |
| `/healthz` | Can the basic HTTP handler respond and identify this service? | No dependency checks | Diagnostic baseline; no lifecycle action unless explicitly configured |
| `/healthz/startup` | Has the application reached our initial acceptance conditions? | Tags `startup`, `live`, or `ready` | Repeated failure exhausts the startup allowance and causes a container restart |
| `/healthz/live` | Is the process in a state that warrants restarting it? | Tag `live` | Repeated failure causes a container restart |
| `/healthz/ready` | Can this instance serve useful traffic now? | Tag `ready` | Failure removes the Pod from eligibility for normal Service traffic |
| `/healthz/noncore` | Are optional dependencies working? | Tag `noncore` | Diagnostic only; does not gate startup, liveness, or readiness |

The paths and tags are our application convention. Kubernetes does not require
these particular names, and `noncore` is not a fourth Kubernetes probe type.

### Why the `z` in `/healthz`?

There is an interesting history behind the name. An
[accepted historical explanation on Stack Overflow](https://stackoverflow.com/a/43381061)
attributes it to Google's internal **z-pages** convention. The trailing `z` reduces
collisions with ordinary application routes. Related diagnostic endpoints include
`/varz`, `/statusz`, and `/rpcz`.

[OpenCensus documentation](https://opencensus.io/zpages/) also describes z-pages as
in-process diagnostic pages. The
[Kubernetes probe tutorial](https://kubernetes.io/docs/tasks/configure-pod-container/configure-liveness-readiness-startup-probes/)
uses `/healthz` for HTTP probes.

Kubernetes' [lineage from Google's Borg](https://kubernetes.io/blog/2015/04/borg-predecessor-to-kubernetes/)
is well documented, but that is not evidence that the specific `/healthz` name was
invented in Borg. The naming explanation above is attributed to its source rather
than presented as a verified invention date or origin in a particular subsystem.

### Startup: protect initialization

A startup probe runs for each container start until it succeeds. While it has not
succeeded, Kubernetes does not execute that container's liveness or readiness
probes. This gives initialization its own failure allowance.

If consecutive failures reach the configured threshold, the kubelet kills the
container; the restart policy determines what happens next. For a Deployment,
containers normally restart.

That can prevent a rollout from becoming ready, but a failed startup probe does
**not itself roll back a release**. Release tooling supplies the rollback policy.
For example, [Helm 3's `--atomic` upgrade option](https://helm.sh/docs/v3/helm/helm_upgrade/)
enables waiting and rolls back a failed upgrade. Its timeout must accommodate the
rollout and initialization work. A startup probe is useful input to this process,
not a universal prerequisite or an automatic rollback mechanism.

### Liveness: restart only when restarting makes sense

Liveness is appropriate for failures such as a deadlocked process that cannot
recover without a restart.

An external database outage is different. Restarting every application container
will not repair that database. Putting external availability in liveness can turn
one dependency failure into a restart storm.

The question I ask before adding a liveness check is:

> Would restarting this process plausibly fix the condition being reported?

### Readiness: keep the process, withdraw traffic

Suppose a service cannot fulfill its business requests without its database.
During a transient connectivity failure, it can report not ready while remaining
alive. Kubernetes then stops selecting that Pod for normal Service traffic.

When connectivity recovers and readiness succeeds again, traffic can resume
without restarting the process.

This also affects ingress traffic routed through the Service. It is not a network
firewall: direct Pod access, existing connections, background work, and specially
configured routing are separate concerns. If every replica shares the same
unavailable core dependency, readiness cannot magically preserve availability.

### The outage that changed our dependency model

At one point, we added a readiness condition requiring the service to be able to
send OpenTelemetry data to our observability platform.

Then that platform experienced an outage. The application containers were still
running, but they reported not ready. A shared telemetry dependency had become a
shared customer-availability dependency.

After discussing the incident with architects, I changed the classification:
every dependency needed an explicit **core** or **noncore** decision.

The test is not whether a dependency is useful. Telemetry is extremely useful.
The test is whether the application can still deliver useful, correct business
behavior while that dependency is unavailable.

- A required database may be core and belong in readiness.
- Initialization requirements may belong in startup.
- Process-local, unrecoverable failures may belong in liveness.
- Optional telemetry export belongs in noncore diagnostics for this design.

"Core" does not mean "put it in every lifecycle probe." We still choose the
appropriate action. Likewise, some applications have business or compliance
requirements that make a normally optional facility essential; classification
must reflect the actual service contract.

Noncore failures remain visible and actionable. They simply do not automatically
withdraw the application's customer traffic.

### An extensible endpoint family

The split between `/healthz` and `/healthz/<kind>` leaves room for more diagnostic
categories. For example, we could introduce `/healthz/future-probe` later.

That requires an explicit endpoint mapping, a selection rule, and a defined
consumer. It does not create a new Kubernetes probe type, and adding a category
must not silently change the meaning of existing startup, live, or ready checks.

The base `/healthz` endpoint remains deliberately small. In our convention it
returns identity and version without consulting dependencies:

```yaml
name: myservice
semver: 1.2.3
```

A successful response means the HTTP handler executed. It does not prove database
readiness, complete configuration correctness, or useful business operation. If
the process never starts its HTTP listener, even this endpoint cannot respond.

### Normal Kubernetes configuration

Here is a sanitized Deployment using the dedicated endpoints. These timings come
from an actual configuration pattern, but they are examples rather than universal
recommendations.

```yaml
apiVersion: apps/v1
kind: Deployment
metadata:
  name: myservice
spec:
  replicas: 2
  selector:
    matchLabels:
      app: myservice
  template:
    metadata:
      labels:
        app: myservice
    spec:
      containers:
        - name: myservice
          image: example.invalid/myservice:1.2.3
          ports:
            - name: http
              containerPort: 8080
          startupProbe:
            httpGet:
              path: /healthz/startup
              port: http
            initialDelaySeconds: 5
            periodSeconds: 10
            timeoutSeconds: 2
            failureThreshold: 6
            successThreshold: 1
          livenessProbe:
            httpGet:
              path: /healthz/live
              port: http
            initialDelaySeconds: 5
            periodSeconds: 10
            timeoutSeconds: 2
            failureThreshold: 3
            successThreshold: 1
          readinessProbe:
            httpGet:
              path: /healthz/ready
              port: http
            initialDelaySeconds: 5
            periodSeconds: 10
            timeoutSeconds: 2
            failureThreshold: 3
            successThreshold: 1
```

The startup allowance is nominally six attempts at ten-second intervals, with an
initial delay. Actual timing also depends on scheduling and request duration.
The other probes tolerate three consecutive failures; one successful readiness
result is sufficient to recover under these settings.

Kubelet HTTP probes connect to the Pod, not through the external gateway. Their
paths therefore omit any public gateway prefix. Applications that validate the
Host header may also require an appropriate probe header.

### A diagnostic escape hatch, not an availability fix

Sometimes a core dependency prevents initialization checks from succeeding, but
I still need to inspect the running application. The baseline `/healthz` endpoint
provides a way to separate "the HTTP application responds" from "the business
dependencies work."

The following configuration deliberately bypasses dependency gating. It belongs
in an **isolated diagnostic deployment**, not a production traffic-serving
replacement.

```yaml
apiVersion: apps/v1
kind: Deployment
metadata:
  name: myservice-diagnostic
spec:
  replicas: 1
  selector:
    matchLabels:
      app: myservice-diagnostic
  template:
    metadata:
      labels:
        app: myservice-diagnostic
    spec:
      containers:
        - name: myservice
          image: example.invalid/myservice:1.2.3
          ports:
            - name: http
              containerPort: 8080
          startupProbe:
            httpGet:
              path: /healthz
              port: http
            initialDelaySeconds: 5
            periodSeconds: 10
            timeoutSeconds: 2
            failureThreshold: 6
            successThreshold: 1
          livenessProbe:
            httpGet:
              path: /healthz
              port: http
            initialDelaySeconds: 5
            periodSeconds: 10
            timeoutSeconds: 2
            failureThreshold: 3
            successThreshold: 1
          readinessProbe:
            httpGet:
              path: /healthz
              port: http
            initialDelaySeconds: 5
            periodSeconds: 10
            timeoutSeconds: 2
            failureThreshold: 3
            successThreshold: 1
```

Before using this mode, verify that no customer-facing Service selector or route
includes these diagnostic Pods, and restrict diagnostic access. Different labels
alone are not a complete isolation policy.

Readiness now says only that `/healthz` responds. Startup dependency acceptance is
bypassed, and liveness tests only the basic handler. This does not repair a failed
database or bypass an application crash before the listener starts.

Before returning an instance to customer traffic, restore the dedicated paths,
verify their behavior, and remove the diagnostic deployment.

## A response humans can read

The detailed endpoints share one response format. This example adapts an observed
startup response, with fictional names, version, and timings:

```yaml
name: myservice
semver: 1.2.3
status: Healthy
totalDuration: 0.5ms
entries:
    backgroundDependencies:
      status: Healthy
      description: Background health probes that may run longer than the HTTP probe timeout.
      duration: 0.4
      data:
        DatabaseProbe: 'Result: Ok, ElapsedMilliseconds: 28'
        ServiceIndexRepositoryProbe: 'Result: Ok, ElapsedMilliseconds: 26'
        ConfigurationRepositoryProbe: 'Result: Ok, ElapsedMilliseconds: 26'
        MetadataRepositoryProbe: 'Result: Ok, ElapsedMilliseconds: 25'
        PolicyRepositoryProbe: 'Result: Ok, ElapsedMilliseconds: 27'
        ProcessingRecordsRepositoryProbe: 'Result: Ok, ElapsedMilliseconds: 26'
        ActorProbe: 'Result: Ok, ElapsedMilliseconds: 16'
        BackgroundProcessingSuccessProbe: 'Result: Ok, ElapsedMilliseconds: 13000'
        BackgroundProcessingErrorHandlingProbe: 'Result: Ok, ElapsedMilliseconds: 13000'
        BackgroundProcessingExceptionHandlingProbe: 'Result: Ok, ElapsedMilliseconds: 13000'
```

There are two different clocks here:

- `totalDuration` is the time ASP.NET Core spent executing the selected health
  checks, not the end-to-end network latency.
- The entry's numeric `duration` is also in milliseconds.
- Values inside `data` describe earlier background operations. They are strings
  containing the operation's outcome and elapsed milliseconds.

A 13-second background operation can therefore appear in a health report whose
checks took less than a millisecond. Those times are not added together. The
request reads a snapshot; it does not rerun or wait for the background operation.
The error-handling and exception-handling names identify test scenarios; `Ok`
means the scenario passed, not that its simulated failure was an operational outage.

There are also two aggregation layers. Our adapter combines background subchecks
into one result. ASP.NET Core then combines the selected registered health-check
results into the report. The YAML writer only formats that report.

### Constructing the YAML in F#

The following writer is adapted from that implementation. It combines a small,
fixed identity header with serialized entry dictionaries. It requires YamlDotNet
in addition to the ASP.NET Core framework references.

The metadata here is deliberately fixed and YAML-safe. If identity fields become
arbitrary input, serialize them too rather than interpolating them unescaped.
Descriptions and data are already handled by the YAML serializer.

```fsharp
open System
open System.Collections.Generic
open System.Diagnostics
open System.Globalization
open System.IO
open System.Net.Http
open System.Threading
open System.Threading.Tasks

open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Diagnostics.HealthChecks
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Diagnostics.HealthChecks
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open YamlDotNet.Serialization
open YamlDotNet.Serialization.NamingConventions

let serviceInfoYaml () =
    "name: myservice\nsemver: 1.2.3\n"

let writeHealthResponse (context: HttpContext) (report: HealthReport) : Task =
    task {
        context.Response.ContentType <- "text/yaml; charset=utf-8"
        use writer = new StringWriter(CultureInfo.InvariantCulture)
        writer.Write(serviceInfoYaml ())
        writer.WriteLine($"status: {report.Status}")

        let totalMilliseconds =
            report.TotalDuration.TotalMilliseconds.ToString(
                "0.####", CultureInfo.InvariantCulture)

        writer.WriteLine($"totalDuration: {totalMilliseconds}ms")

        let entries: IDictionary<string, obj> =
            report.Entries
            |> Seq.map (fun pair ->
                let entry = pair.Value
                let data: IDictionary<string, obj> =
                    entry.Data
                    |> Seq.map (fun item ->
                        let value =
                            if isNull item.Value then "null"
                            else Convert.ToString(item.Value, CultureInfo.InvariantCulture)
                        item.Key, box value)
                    |> dict

                let fields: IDictionary<string, obj> =
                    dict [
                        "status", box (entry.Status.ToString())
                        "description", box entry.Description
                        "duration", box entry.Duration.TotalMilliseconds
                        "data", box data
                    ]

                pair.Key, box fields)
            |> dict

        let serializer =
            SerializerBuilder()
                .WithNamingConvention(CamelCaseNamingConvention.Instance)
                .Build()

        writer.WriteLine("entries:")
        use reader = new StringReader(serializer.Serialize(entries))
        let mutable line = reader.ReadLine()

        while not (isNull line) do
            writer.WriteLine($"    {line}")
            line <- reader.ReadLine()

        do! context.Response.WriteAsync(
            writer.ToString(), context.RequestAborted)
    }
```

The writer sets the content type, writes the overall fields, builds one dictionary
per report entry, serializes the entries, and indents that serialized block.
Data values are converted to strings to match this diagnostic contract.

It does not choose the HTTP status code: the health-check middleware does that.
Kubernetes reads that status code, not the YAML contents. Its HTTP probes consider
200–399 successful; our normal health-check mapping uses 200 and 503.

The base `/healthz` endpoint is different: it returns only identity/version, not
a dependency report.

## ASP.NET Core Health Checks: the foundation

[Health checks in ASP.NET Core](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/health-checks?view=aspnetcore-11.0)
describes the framework components on which this approach is built:

- `AddHealthChecks` registers health-check infrastructure with DI.
- An `IHealthCheck` implements `CheckHealthAsync` and returns a `HealthCheckResult`.
- Results can be `Healthy`, `Degraded`, or `Unhealthy`, with descriptions and data.
- `MapHealthChecks` exposes the selected checks at an HTTP path.
- `HealthCheckOptions.Predicate` filters registrations, commonly by tags.
- `HealthCheckOptions.ResponseWriter` replaces the default plain-text output.

The framework's default HTTP mapping is:

| Result | HTTP status |
| --- | --- |
| Healthy | 200 |
| Degraded | 200 |
| Unhealthy | 503 |

The report uses the worst result: Unhealthy takes precedence over Degraded, which
takes precedence over Healthy. A degraded result therefore still passes a
status-code-only Kubernetes probe unless the mapping is changed.

With no selected checks, an endpoint can return Healthy. That is useful for a
minimal process check, but the route name alone does not prove any dependency was
tested.

By default, checks run when the endpoint is requested. They do not automatically
become background monitors. The framework also adds no-cache headers by default
to its health responses; reading a monitoring snapshot is different from allowing
an HTTP cache to serve old responses.

Our YAML format, tags, and five-endpoint contract are application policy layered
on top of these standard mechanisms. The reference above describes .NET 11;
the examples below use established APIs and do not depend on a .NET 11-only feature.

## Background monitoring behind immediate HTTP responses

The most important performance rule in this design is simple:

> A health endpoint must not wait for a slow dependency operation.

Increasing an HTTP probe timeout to cover a minute-long test is not the same as
making the health endpoint responsive. Instead, separate monitoring execution
from the HTTP request:

```text
DI-registered background probes
             |
             v
BackgroundService runs a monitoring cycle
             |
             v
Singleton publishes the completed snapshot
             |
             v
IHealthCheck reads the snapshot on request
             |
             v
ASP.NET Core builds HealthReport
             |
             v
Shared YAML writer produces the response
```

In the implementation that inspired this example, a background cycle runs checks
concurrently, starts with initialization reported as unhealthy, retries shortly
after failure, and waits longer after success.

The simplified F# implementation below follows that pattern. It adds short
synchronization around snapshot publication and reads so the teaching example
does not rely on unsynchronized mutable state.

### The probe contract and shared snapshot

```fsharp
type IBackgroundProbe =
    abstract Name: string
    abstract CheckAsync: CancellationToken -> Task<Result<unit, string>>

type ProbeResult = {
    Name: string
    Result: Result<unit, string>
    Duration: TimeSpan
}

type BackgroundHealthSnapshot() =
    let gate = obj()
    let mutable latest: ProbeResult array option = None

    member _.Publish(results: ProbeResult array) =
        let snapshot = Array.copy results
        lock gate (fun () -> latest <- Some snapshot)

    interface IHealthCheck with
        member _.CheckHealthAsync(_, _) =
            let snapshot = lock gate (fun () -> latest)

            let result =
                match snapshot with
                | None ->
                    HealthCheckResult.Unhealthy(
                        "Background checks have not completed.")
                | Some results ->
                    let data: IReadOnlyDictionary<string, obj> =
                        results
                        |> Seq.map (fun item ->
                            let outcome =
                                match item.Result with
                                | Ok () -> "Ok"
                                | Error message -> $"Error: {message}"

                            let summary =
                                String.Format(
                                    CultureInfo.InvariantCulture,
                                    "Result: {0}, ElapsedMilliseconds: {1}",
                                    outcome,
                                    item.Duration.TotalMilliseconds)

                            item.Name, box summary)
                        |> dict
                        |> Dictionary<string, obj>
                        :> IReadOnlyDictionary<string, obj>

                    let description =
                        "Background health probes that may run longer than the HTTP probe timeout."

                    if results |> Array.forall (fun item -> Result.isOk item.Result) then
                        HealthCheckResult.Healthy(description, data)
                    else
                        HealthCheckResult.Unhealthy(description, data = data)

            Task.FromResult(result)
```

Publication replaces the snapshot as one operation. The HTTP adapter takes a short
lock to obtain the snapshot reference, then releases it before aggregation or
serialization. It never holds that lock while a dependency request is running.

Until the first monitoring cycle completes, it reports Unhealthy rather than
inventing a successful result. Probe names must be unique, and returned failure
messages must be safe to expose.

### A hosted background worker

```fsharp
type BackgroundProbeWorker(
    probes: IEnumerable<IBackgroundProbe>,
    snapshot: BackgroundHealthSnapshot,
    logger: ILogger<BackgroundProbeWorker>
) =
    inherit BackgroundService()

    let probeList = probes |> Seq.toArray

    do
        if probeList.Length = 0 then
            invalidArg (nameof probes) "At least one background probe is required."

    let runProbe (probe: IBackgroundProbe) (stoppingToken: CancellationToken) =
        task {
            let stopwatch = Stopwatch.StartNew()
            let! result =
                task {
                    try
                        return! probe.CheckAsync(stoppingToken)
                    with
                    | :? HttpRequestException as error ->
                        logger.LogError(error, "Probe {ProbeName} failed.", probe.Name)
                        return Error "Dependency connection failed."
                    | :? TimeoutException as error ->
                        logger.LogError(error, "Probe {ProbeName} timed out.", probe.Name)
                        return Error "Dependency operation timed out."
                }

            stopwatch.Stop()
            return {
                Name = probe.Name
                Result = result
                Duration = stopwatch.Elapsed
            }
        }

    override _.ExecuteAsync(stoppingToken: CancellationToken) : Task =
        task {
            while not stoppingToken.IsCancellationRequested do
                let operations =
                    probeList
                    |> Array.map (fun probe -> runProbe probe stoppingToken)

                let! results = Task.WhenAll(operations)
                snapshot.Publish(results)

                let allHealthy =
                    results |> Array.forall (fun item -> Result.isOk item.Result)

                if not allHealthy then
                    logger.LogWarning("A background monitoring cycle reported failures.")

                let interval =
                    if allHealthy then TimeSpan.FromSeconds(30.0)
                    else TimeSpan.FromSeconds(1.0)

                do! Task.Delay(interval, stoppingToken)
        }
```

The worker measures each operation, waits for the cycle to complete, and publishes
the results. The retry delay is added **after** execution time; it is not an exact
one-second or thirty-second sampling period.

Cancellation is passed to the probes and the delay. Normal shutdown cancellation
is allowed to propagate. Expected connection and timeout exceptions are logged
and converted to safe failure descriptions; unexpected failures are not silently
turned into successful health results.

Real probe implementations must also bound their operations and honor
cancellation. A stuck operation otherwise prevents the cycle from publishing,
even though HTTP requests can still read the previous snapshot.

For demonstration, this probe takes longer than a minute:

```fsharp
type SlowDependencyProbe() =
    interface IBackgroundProbe with
        member _.Name = "SlowDependencyProbe"

        member _.CheckAsync(cancellationToken) =
            task {
                do! Task.Delay(TimeSpan.FromSeconds(75.0), cancellationToken)
                return Ok ()
            }
```

This is a latency simulation, not a database health check. Replace it with the
dependency's supported, preferably non-mutating health operation in a real service.
The 75-second simulation exceeds the earlier illustrative startup allowance.
If using it with that Deployment, increase the startup budget to cover the worst
case, for example `failureThreshold: 12` at a ten-second interval. Fast HTTP
responses do not make the underlying initialization finish sooner.

### DI registration and endpoint mapping

The critical DI detail is that the hosted worker and HTTP health check must use
the **same singleton snapshot**.

```fsharp
let createApplication () =
    let builder = WebApplication.CreateBuilder()

    builder.Services.AddSingleton<IBackgroundProbe, SlowDependencyProbe>() |> ignore
    builder.Services.AddSingleton<BackgroundHealthSnapshot>() |> ignore
    builder.Services.AddHostedService<BackgroundProbeWorker>() |> ignore

    builder.Services.AddHealthChecks()
        .Add(
            HealthCheckRegistration(
                name = "backgroundDependencies",
                factory = Func<IServiceProvider, IHealthCheck>(fun services ->
                    services.GetRequiredService<BackgroundHealthSnapshot>() :> IHealthCheck),
                failureStatus = Nullable<HealthStatus>(),
                tags = [ "startup" ]))
    |> ignore

    let app = builder.Build()

    app.MapGet("/healthz", Func<string>(serviceInfoYaml)) |> ignore

    let mapHealthEndpoint (kind: string) (tags: string list) =
        let options = HealthCheckOptions()
        options.Predicate <-
            Func<HealthCheckRegistration, bool>(fun registration ->
                tags |> List.exists registration.Tags.Contains)
        options.ResponseWriter <-
            Func<HttpContext, HealthReport, Task>(fun context report ->
                writeHealthResponse context report)

        app.MapHealthChecks($"/healthz/{kind}", options) |> ignore

    mapHealthEndpoint "startup" [ "startup"; "live"; "ready" ]
    mapHealthEndpoint "live" [ "live" ]
    mapHealthEndpoint "ready" [ "ready" ]
    mapHealthEndpoint "noncore" [ "noncore" ]
    app

let runService () =
    let app = createApplication ()
    app.Run()
```

Place the five F# blocks in order and call `runService ()` from the application's
entry point. Application construction happens explicitly, not as a module-load
side effect. These samples were compiled against .NET 10 with the
`Microsoft.AspNetCore.App` framework reference and YamlDotNet 16.3.0.

The snapshot is registered once and resolved by the health-check factory. Registering
a separate health-check instance with its own state would break the relationship:
the worker could update one object while HTTP requests read another.

This sample deliberately matches a **startup-only** background registration.
It has no registered live, ready, or noncore checks, so those filtered endpoints
report Healthy without evaluating dependencies. To continuously gate traffic on
a core dependency, register an appropriate cached check with `ready`; to report
optional exporter health, register a cached check with `noncore`.

Do not move all background checks into readiness automatically. Some test
operations are suitable only for initial acceptance, and some dependencies are
not required for serving requests. Each registration needs its own policy.

### What "immediate" means

While the 75-second operation runs, `/healthz/startup` reads the previous snapshot
or returns the initial Unhealthy result. It does not wait 75 seconds. The base
endpoint and the other filtered endpoints also avoid that operation.

This is the architectural meaning of immediate: **no slow monitoring work on the
request path**. It is not a hard real-time guarantee. Scheduling, report size,
serialization, network latency, and any other selected health check still matter.

For the pattern to remain reliable:

- Every check selected by a lifecycle endpoint must return cheaply.
- Monitoring operations need deadlines and cancellation.
- Snapshot age and a stalled or failed worker must be observable. This sample
  retains the last completed result; it does not implement expiration.
- A freshness policy should inspect timestamps locally, not wait for a fresh
  network request inside the HTTP handler.
- Keep health responses small and restrict diagnostic exposure appropriately.
- Do not include credentials, downstream response bodies, or raw sensitive
  exception messages in public health responses.

Telemetry monitoring can use the same principle without a separate polling
request. In the design behind this article, the exporter HTTP handler records
the latest successful or failed request outcome. The noncore check reads that
stored state immediately, initially reporting that no result is available.

That indicates the observed export-request outcome, not a guarantee that every
record has been processed by the observability backend.

For example, a noncore response can be unhealthy while readiness stays healthy:

```yaml
name: myservice
semver: 1.2.3
status: Unhealthy
totalDuration: 0.2ms
entries:
    telemetryExporter:
      status: Unhealthy
      description: Telemetry export is temporarily unavailable.
      duration: 0.1
      data: {}
```

The noncore endpoint returns 503 under the normal mapping, but Kubernetes does not
use it as a lifecycle probe in this design. Operators can investigate telemetry
without unnecessarily withdrawing customer traffic.

## The contract is more important than the number of checks

The real benefit was not having five endpoints. It was making their meaning
predictable across services.

Before adding a check, decide which question it answers and which action should
follow failure. Keep optional dependencies out of lifecycle gating, run slow
monitoring independently, and give operators a consistent response they can read.

Standard framework components make the implementation easier to understand.
Explicit application policy makes it safer to operate.

## References

- [Kubernetes: liveness, readiness, and startup probes](https://kubernetes.io/docs/concepts/workloads/pods/probes/)
- [Kubernetes: configure probes and their thresholds](https://kubernetes.io/docs/tasks/configure-pod-container/configure-liveness-readiness-startup-probes/)
- [ASP.NET Core Health Checks (.NET 11)](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/health-checks?view=aspnetcore-11.0)
- [Helm 3 upgrade and atomic rollback](https://helm.sh/docs/v3/helm/helm_upgrade/)
- [Historical explanation of Google's z-pages naming](https://stackoverflow.com/a/43381061)
- [OpenCensus z-pages](https://opencensus.io/zpages/)

The Kubernetes API server's own `/healthz` endpoint was
[deprecated in favor of `/livez` and `/readyz`](https://kubernetes.io/docs/reference/using-api/health-checks/).
That API-server change does not prohibit application endpoints named `/healthz`.
