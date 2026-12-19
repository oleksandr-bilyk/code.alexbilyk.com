---
published: true
---

# Run Compose on Demand Inside a Rootless Podman Dev Container on WSL2

Opening VS Code used to start our SDK, MongoDB, an identity emulator, and a
telemetry stack. Most of the time I only needed to edit code or build it.
Compose wasn't the problem; starting every dependency whenever I opened the
editor was.

I moved Compose **inside** a single SDK Dev Container. Opening the workspace
starts the SDK and its private Podman API. A targeted task starts one service;
F5 selects a profile and starts its dependencies. The useful rule is simple:
keep the tools ready, but start dependencies on demand.

## Two Podman engines, two network boundaries

```text
Windows: VS Code
  -> WSL2: Azure Linux 4, source files on the Linux filesystem
      -> outer rootless Podman: starts the SDK Dev Container
          -> SDK Dev Container: app, private inner Podman API, Compose
              -> inner Podman: MongoDB, telemetry, optional Azure Double
```

VS Code uses the outer Podman engine to start the
[Dev Container](https://containers.dev/supporting). Its Dockerfile builds an
OCI image; it doesn't require a Docker daemon. Inside the SDK container, a
second rootless Podman engine provides the API that Compose talks to.

`network_mode: host` is easy to misread. For inner Podman, "host" means the
**SDK container's network namespace**. That's why the app and MongoDB can
communicate through `127.0.0.1:27017`. It is not the WSL host's loopback or
Windows' loopback. The outer container uses `slirp4netns` in this example.
That worked here; it isn't a universal fix for VPN or DNS problems.

## Set up Azure Linux 4 on WSL2

I ran this setup on **Azure Linux 4 in WSL2**. The companion Dev Container
also uses an **Azure Linux 4 .NET SDK image**.

1. Open a terminal in your Azure Linux 4 WSL2 distro. An
   [imported WSL distro](https://learn.microsoft.com/en-us/windows/wsl/use-custom-distro)
   can default to root. Use a regular Linux user with nonoverlapping
   subordinate UID and GID ranges in `/etc/subuid` and `/etc/subgid`.
2. Install Podman, `slirp4netns`, and the packages that provide `newuidmap`
   and `newgidmap` from the repositories your environment allows. Before
   nesting anything, check `id -u`, `podman info`, and
   `podman unshare cat /proc/self/uid_map`. Compose is installed inside the
   SDK image; the WSL host doesn't need it.
3. Clone the blog repo under your Linux home, not `/mnt/c`. Open the
   companion's `code/` folder using VS Code's WSL connection. In the WSL
   settings for VS Code, set `dev.containers.dockerPath` to `podman`, then
   reopen the folder in the Dev Container. See the
   [companion setup and smoke test](./code/README.md) for exact commands and
   expected results.

## What makes the inner engine different

The outer `keep-id` mapping maps your WSL UID and GID to the SDK account, so
it can edit the native Linux bind mount. The *inner* account's subordinate
UID/GID range must fit inside the IDs delegated to the outer namespace. The
provided image uses IDs `10000` through `65535`; check the actual outer
mapping rather than copying those numbers to a host with a smaller delegation.

The SDK starts [`podman system service --time=0`](https://docs.podman.io/en/stable/markdown/podman-system-service.1.html)
as its regular user. Its socket lives in a private runtime tmpfs directory,
and `DOCKER_HOST` points Compose to it. Don't mount the outer WSL socket or
publish either Podman API: access to an API gives callers control of its
engine. The example sets the outer seccomp profile to unconfined so nested
namespace operations work. The container isn't privileged, but disabling
seccomp still weakens a host protection. Use a trusted workspace and don't
turn off other host protections just to make nesting work.

The inner engine uses `vfs` as a compatibility fallback. It copies layers,
so it can use more disk and take longer than overlay storage.
`cgroups = "disabled"` keeps inner containers in the outer SDK cgroup instead
of requesting cgroups that haven't been delegated. The `cgroupfs` manager
doesn't require systemd, and the `k8s-file` log driver gives Compose readable
file logs without journald or Kubernetes.

## Keep package and image caches across rebuilds

I kept the checkout on the
[Linux side of WSL](https://learn.microsoft.com/en-us/windows/wsl/filesystems)
and used four named volumes in
[`devcontainer.json`](https://github.com/oleksandr-bilyk/code.alexbilyk.com/blob/main/posts/2026/2026-12-19-rootless-podman-compose-wsl2/code/.devcontainer/devcontainer.json). The
`${devcontainerId}` prefix scopes them to this Dev Container, so recreating
the SDK container doesn't mean starting with an empty cache.

| Volume suffix | Mount target | What it saves |
| --- | --- | --- |
| `-engine` | `/home/sdk/.local/share/containers` | Preserves the inner Podman store so image pulls and builds can reuse layers already on disk. |
| `-extensions` | `/home/sdk/.vscode-server` | Keeps VS Code Server and its remote extensions so they don't need to be reinstalled on every rebuild. |
| `-nuget` | `/home/sdk/.nuget/packages` | Lets `dotnet restore` reuse packages already in NuGet's global packages folder. |
| `-npm` | `/home/sdk/.npm` | Lets npm reuse downloaded package data without persisting `node_modules`. |

These mounts help with work **inside** the SDK container. They don't cache
the outer Dockerfile build, and I didn't mount credentials or the whole home
directory. Cache misses still need network access. I observed fewer repeated
downloads; I didn't benchmark build times.

The Dev Container installs C# for the `coreclr` debugger (also useful for an
F# web service), Ionide for F# language tooling, MongoDB for VS Code for local
data, and Container Tools for containers and logs. These are automatic
Dev Container installs, not workspace extension recommendations.

## What F5 starts

| Profile | Starts in the public example | Application settings |
| --- | --- | --- |
| Connected | MongoDB | Separate local database; no identity or cloud telemetry endpoints configured |
| Hermetic | MongoDB and [Grafana LGTM](https://grafana.com/docs/opentelemetry/docker-lgtm/) | Different local database; OTLP/HTTP target on SDK loopback |

[Compose profiles](https://docs.docker.com/compose/how-tos/profiles/) define
which services belong to each profile. The MongoDB and LGTM tasks start one
service each. Switching profiles doesn't stop services that are already
running. MongoDB is a single-node replica set; its task initializes it only
when needed and checks for a writable primary without relying on a systemd
health timer. MongoDB and LGTM have separate data volumes. Stop or rebuild
the SDK and its inner processes stop too; named volumes remain unless you
explicitly delete them.

The companion's tiny ASP.NET app only reports the selected settings; it
doesn't connect to MongoDB, sign in, or export telemetry. An instrumented app
can send OTLP/HTTP to `http://127.0.0.1:4318`. The optional Prometheus config
shows how to promote a few resource attributes and accept slightly late
samples. "Hermetic" here means the app's dependencies are local. It does not
mean network egress is blocked.

## Add Azure Double only when you need sign-in

Azure Double isn't part of either default F5 profile. When I needed local
Entra sign-in, I started it separately on the SDK container's loopback. The
[optional Compose overlay](./code/README.md#optional-bring-your-own-azure-double-image)
expects you to supply an Entra-capable image that can serve your TLS
certificate for `localhost`. Load that image into **inner** Podman, not the
WSL host's image store. Keep the management API on loopback; don't forward it.

[Test Your App's Entra Sign-In Locally with Azure Double](../2026-12-19-local-entra-sign-in-with-azure-double/index.md)
covers the rest: getting the browser and SDK to trust the local HTTPS
endpoint, configuring the callback, and redeeming the authorization code.

## What I verified

In the original Azure Linux 4 setup, opening and building the workspace left
all dependency containers stopped. I also tested targeted startup and data
persistence across a rebuild. A disposable headless Chromium in the SDK
network namespace completed sign-in and an authenticated reload with
certificate verification on. In a separate run, telemetry reached
Prometheus. These tests don't cover the Windows browser UI or real Entra
sign-in. The companion is a separate example; its README lists what was
verified with that version and what still needs an end-to-end test.
