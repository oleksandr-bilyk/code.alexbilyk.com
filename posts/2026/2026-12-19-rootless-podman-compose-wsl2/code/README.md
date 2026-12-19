# On-demand Compose companion

Clone the blog repository under your WSL user's Linux home and open this
`code/` directory as the VS Code workspace from WSL. Use rootless Podman
with `slirp4netns` on the WSL host. Install VS Code's WSL and Dev Containers
extensions, set `dev.containers.dockerPath` to `podman` in the WSL settings,
and select **Dev Containers: Reopen in Container**.

The WSL host and the SDK image both run Azure Linux 4. On the WSL host,
install Podman, `slirp4netns`, and the packages that provide `newuidmap` and
`newgidmap` from your enabled repositories. Check that all four commands are
available with `command -v podman slirp4netns newuidmap newgidmap`. Compose
is installed in the SDK and isn't required on the WSL host.

Use a regular Linux user and check the outer Podman configuration first:

```sh
podman info --format '{{.Host.Security.Rootless}}'
podman unshare cat /proc/self/uid_map
podman unshare cat /proc/self/gid_map
```

Expect `true` and enough delegated IDs to cover the image's inner range
(`10000` through `65535` in the outer keep-id namespace). Package availability
doesn't guarantee the required namespace, seccomp, mount, or networking
behavior across WSL releases. If the inner engine cannot start, check the
SDK container logs from WSL and inspect `/proc/self/uid_map` and
`/proc/self/gid_map` inside the SDK before modifying the setup. Don't use
privileged mode or mount the outer Podman socket as a fix.
This example relaxes the outer seccomp profile; run only trusted code and
images and use the settings your environment permits.

## Smoke test from the SDK terminal

1. Run `podman info --format '{{.Host.Security.Rootless}}'`, `docker-compose version`,
   and `podman ps`. On a fresh setup, the inner daemon must be rootless and the
   service list empty. `dotnet build Demo.csproj` should not change that list.
2. From the workspace root, inspect both profiles:

   ```sh
   docker-compose -f .devcontainer/compose.yml --profile connected config --services
   docker-compose -f .devcontainer/compose.yml --profile hermetic config --services
   ```

   Expect `mongo` for Connected and `mongo` plus `lgtm` for Hermetic.
3. Run `bash .devcontainer/deps.sh mongo`. It waits for the replica set to
   report a writable primary. `podman ps` should show MongoDB but not LGTM.
   Optionally insert a synthetic document:

   ```sh
   docker-compose -f .devcontainer/compose.yml exec -T mongo mongosh --quiet --eval 'db.getSiblingDB("demo_connected").smoke.updateOne({_id:"hello"},{$set:{ok:true}},{upsert:true})'
   ```

4. Run `docker-compose -f .devcontainer/compose.yml stop mongo`, then run the
   Mongo task again. Check the document with the same `exec` command, replacing
   the JavaScript with `db.getSiblingDB("demo_connected").smoke.findOne({_id:"hello"})`.
   Do not use `down -v` if you want to keep the data.
5. To add telemetry, run `bash .devcontainer/deps.sh lgtm` and wait for
   `curl -fsS http://127.0.0.1:3000/api/health` to succeed. Inspect containers
   with `podman ps` and logs with `docker-compose -f .devcontainer/compose.yml logs lgtm`.
   This stack is for local development only. It binds in the SDK namespace;
   don't publish the ports or use it in a shared or untrusted environment.

F5 selects Connected or Hermetic and launches the supplied .NET 10 demo at
`http://127.0.0.1:8080/`. Use the integrated browser with its remote proxy or
`curl` from the SDK terminal. The app reports the profile's database name
and optional OTLP endpoint but doesn't use those services itself. Services
started by another profile keep running until stopped explicitly.

To opt into the example Prometheus settings, run:

```sh
docker-compose -f .devcontainer/compose.yml -f .devcontainer/compose.prometheus.yml up -d lgtm
```

This replaces LGTM's bundled Prometheus config with a short list of promoted
attributes and a five-minute out-of-order window. The pinned LGTM image
enables native histograms in its Prometheus startup command. The example
doesn't generate native histograms; you need an instrumented app that emits
them. Stop the base services without removing the data volumes with
`docker-compose -f .devcontainer/compose.yml --profile hermetic down`.

## Optional: bring your own Azure Double image

Use a Linux image with an Entra-capable `azure-double` on `PATH` that supports
`--host-certificate` for `localhost`. Provide an archive outside the checkout
that the SDK can read, and run `podman load --input /path/to/image.tar` in
the SDK terminal if the tag doesn't already exist in its inner store. Use
`podman image exists` to check the exact tag. The overlay never pulls it.

Generate local development certificates as described in
[Azure/double#287](https://github.com/Azure/double/issues/287). Make a separate
read-only staging directory visible to the SDK. Use `localhost.crt` and
`localhost.key` for the TLS server pair; ensure the emulator's runtime user
can read them without making the private key world-readable. Set
`AZURE_DOUBLE_TLS_DIR` to the absolute SDK-visible directory and
`AZURE_DOUBLE_IMAGE` to the exact imported tag. Keep the CA signing key
and application assertion key out of this directory.

```sh
docker-compose -f .devcontainer/compose.yml -f .devcontainer/compose.entra.yml up -d entra
```

Add the public CA certificate to the SDK app's trusted root bundle, preserving
the existing roots, and configure the browser trust separately if allowed.
Use `https://localhost:8443` for the authority's origin. Register a synthetic
tenant and its app/callback using the
[local sign-in instructions](https://github.com/Azure/double/blob/main/docs/services/entra/README.md#local-sign-in).
Use an OIDC-enabled app configured with that tenant and a separate development
client assertion key. The supplied demo doesn't implement OIDC. The management
API is for loopback only. Stop `entra` with the same two Compose files when
finished.

## What was checked

On Azure Linux 4 WSL2, the SDK image built, the nested rootless API responded
on its private socket with no dependency containers running, and the
MongoDB-only task reached a writable primary. Compose resolved both profiles
and both overlays. The ASP.NET demo built and returned the expected settings
for each profile when run separately on loopback.

VS Code reopen and F5, data across rebuilds, LGTM, and Azure Double sign-in
were not exercised end to end with this companion.
