---
name: azure-linux-nuget-auth
description: Refresh or inspect Azure Artifacts NuGet credentials in Linux or WSL using an existing Azure CLI session.
---

# Azure Artifacts NuGet authentication

Use this helper only when the user explicitly wants to manage Azure Artifacts NuGet credentials in Linux or WSL.

- Prefer Microsoft's Azure Artifacts Credential Provider. This helper is a standalone alternative; it does not sign in or bypass Conditional Access.
- Run from a trusted checkout and directory with the intended `NuGet.config`. The default action discovers one enabled Azure Artifacts source. Use `--config` and `--source-key` to choose explicitly.
- Credentials are keyed by NuGet source name, not bound to a URL. Require trusted source configuration and distinct source names for different endpoints.
- Before running the default refresh or `--force`, get explicit user approval: the helper can write a plaintext token to `~/.nuget/NuGet/NuGet.Config` (owner-only `0600`). Run `dotnet restore` only when requested. The normal NuGet config hierarchy applies.
- The helper reuses the current Azure CLI session and requests an Azure DevOps token. Never run `az login` automatically. Set `AZ_CLI` to an executable path when needed; Windows and Linux Azure CLI installations have separate sign-in contexts.
- `status` is read-only and checks the stored token's expiry claim only. It doesn't verify the signature or prove that the feed accepts the token.
- `--env-only` is only for the Azure Artifacts Credential Provider and requires a feed endpoint. Its stdout contains the token; never log, paste, or relay that output.
- The optional cron installer supports `--dry-run`. Get explicit approval before a real install: its preflight may update credentials, and installation may install/enable `crond` and change the user's crontab. It schedules one source per user, every five minutes by default; WSL must be running for the job to run.
- A scheduled log entry showing `Updated` is evidence the scheduled process ran; a freshness skip or installer preflight does not verify scheduled Windows CLI interoperability.
