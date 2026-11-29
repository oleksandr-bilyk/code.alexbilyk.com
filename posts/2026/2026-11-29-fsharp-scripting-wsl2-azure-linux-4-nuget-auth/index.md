# F# scripting: for WSL2 Azure Linux 4 NuGet auth

My private NuGet restore from WSL2 on Azure Linux 4 returned `401`. One distinct failure happens when Azure CLI sign-in falls back to Entra device-code flow and organization policy blocks it. Microsoft describes device-code flow as high-risk because it can be used in phishing attacks, and recommends blocking it wherever possible. A `401` alone doesn't prove this is the cause.

The helper reuses an already-approved Azure CLI session. It doesn't start a device-code sign-in, bypass policy, or make Windows and Linux CLI token caches shared.

## Functional Core, even in a script

This follows the Functional Core idea from my [Event Sourcing Functional on F# and Rust](../2026-11-19-event-sourcing-functional/index.md) the shared principle is explicit data in, data out.

Here's the structure of the real [assets/azure-linux-nuget-auth/nuget-auth.fsx](assets/azure-linux-nuget-auth/nuget-auth.fsx) script, simplified to show responsibilities:

```fsharp
module Core =
    // parseArguments: argv -> validated options
    // selectSource: source key + NuGet.config XML -> enabled Azure Artifacts feed
    // hasFreshCredentials / checkStatus: explicit time + config bytes -> decision
    // updateCredentials: config bytes + token -> new config bytes

module Infra =
    // Real clock, file reads/writes, locking, Azure CLI process.
    // No credential-selection or expiry policy.

let main () =
    // Parse -> select source -> check freshness.
    // If needed: get token -> Core.validateToken/updateCredentials -> write config.
    // Status and provider environment export are separate actions.
```

In the script, `Core` functions operate on explicit inputs: source discovery consumes XML bytes, freshness and status checks receive a time and config bytes, and credential updates return new bytes without writing files. That makes useful tests straightforward: pass fixture `NuGet.config` bytes and a source key to `selectSource`, fixed times around token expiry to `hasFreshCredentials` or `checkStatus`, and inspect the bytes from `updateCredentials`. These core tests need no Azure sign-in or mocked CLI. `Infra` and `main` still need separate checks for file permissions, locking, process invocation, and error handling.

## Use the helper

For Azure Artifacts, Microsoft's [Credential Provider for `dotnet`](https://learn.microsoft.com/en-us/azure/devops/artifacts/nuget/dotnet-setup?view=azure-devops) is the supported first choice. This standalone helper is an alternative that uses the current `az` session. Copy the [skill folder](assets/azure-linux-nuget-auth/) into `.github/skills/azure-linux-nuget-auth/` in a trusted checkout; it contains the [F# helper](assets/azure-linux-nuget-auth/nuget-auth.fsx), [cron installer](assets/azure-linux-nuget-auth/install-nuget-auth-cron.sh), and `SKILL.md`.

Run it from the solution directory with a trusted `NuGet.config`:

For example, replace `ORG`, `PROJECT`, and `FEED` with your Azure Artifacts values. Keep credentials out of this repository-level file:

```xml
<configuration>
  <packageSources>
    <clear />
    <add key="PrivateFeed" value="https://pkgs.dev.azure.com/ORG/PROJECT/_packaging/FEED/nuget/v3/index.json" />
  </packageSources>
</configuration>
```

Because `PrivateFeed` is the only enabled Azure Artifacts source here, the helper selects it automatically.

```bash
helper=/path/to/nuget-auth.fsx
dotnet fsi "$helper"
dotnet restore ./Example.sln
```

The helper selects the sole enabled Azure Artifacts source, requests a short-lived Azure DevOps token if the saved credential is missing or near expiry, and updates the user-level `~/.nuget/NuGet/NuGet.Config`. NuGet then uses its normal config hierarchy during restore. Select among feeds or force a refresh with `dotnet fsi "$helper" -- --config ./NuGet.config --source-key PrivateFeed --force`; `dotnet fsi "$helper" -- status --source-key PrivateFeed` checks local expiry without refreshing. Set `AZ_CLI` to an executable path to choose the Azure CLI launcher. Windows and Linux installations have separate sign-in contexts.

The user config contains a plaintext token, protected with owner-only `0600` permissions. NuGet credentials are keyed by source name, not bound to a URL; use trusted configs and different source names for different endpoints. Local `status` only reads the token expiry claim. It doesn't verify the token signature, prove feed access, or confirm permissions. Only `--env-only` needs a feed endpoint because the Credential Provider's `VSS_NUGET_EXTERNAL_FEED_ENDPOINTS` variable maps credentials to an endpoint. It prints an environment export containing the token; never log or paste that output.

## Optional scheduled refresh

The [cron installer](assets/azure-linux-nuget-auth/install-nuget-auth-cron.sh) previews changes with `--dry-run`; it schedules one source per user, every five minutes by default. Don't run the installer without approval: its preflight can update NuGet credentials, and installation can install/enable `crond` and write the user's crontab. WSL must be running for the job to run. To verify a Windows CLI launcher through WSL interoperability, look for a real scheduled `Updated` entry in the log; a freshness skip or installer preflight isn't proof the scheduled process launched the Windows CLI.

Even a small script benefits from a functional core. Keep decisions pure and effects at the edge.

### References

* [Issue Entra tokens with Azure CLI](https://learn.microsoft.com/en-us/azure/devops/cli/entra-tokens)
* [Consuming packages from authenticated feeds](https://learn.microsoft.com/en-us/nuget/consume-packages/consuming-packages-authenticated-feeds)
* [Connect to Azure Artifacts feeds with `dotnet`](https://learn.microsoft.com/en-us/azure/devops/artifacts/nuget/dotnet-setup?view=azure-devops)
* [Microsoft Entra device-code flow and Conditional Access](https://learn.microsoft.com/en-us/entra/identity/conditional-access/concept-authentication-flows#device-code-flow)
