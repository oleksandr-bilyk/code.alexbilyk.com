#!/usr/bin/env bash
# Install one NuGet refresh job per WSL user, not per Git worktree. Cron runs
# a copy of the F# helper in ~/.local/bin, so it survives branch switches and
# worktree removal. The helper reuses an existing Azure CLI sign-in; it does
# not sign in on its own.
set -euo pipefail

interval=5
action=install
dry_run=0
update=0
script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source_helper="$script_dir/nuget-auth.fsx"
bin_dir="$HOME/.local/bin"
helper="$bin_dir/azure-artifacts-nuget-auth.fsx"
state_dir="${XDG_STATE_HOME:-$HOME/.local/state}/azure-artifacts-nuget-auth"
log="$state_dir/cron.log"
mark_begin="# >>> azure-artifacts-nuget-auth (managed) >>>"
mark_end="# <<< azure-artifacts-nuget-auth (managed) <<<"
source_args=()

while [[ $# -gt 0 ]]; do
  case "$1" in
    --interval)
      [[ $# -ge 2 ]] || { echo "Missing value for --interval" >&2; exit 2; }
      interval="$2"; shift 2 ;;
    --config|--source-key)
      [[ $# -ge 2 ]] || { echo "Missing value for $1" >&2; exit 2; }
      source_args+=("$1" "$2"); shift 2 ;;
    --dry-run) dry_run=1; shift ;;
    --update) update=1; shift ;;
    --status) action=status; shift ;;
    --uninstall) action=uninstall; shift ;;
    -h|--help)
      echo "Usage: $0 [--config PATH] [--source-key KEY] [--interval MIN] [--dry-run] [--update]"
      echo "       $0 --status | --uninstall [--dry-run]"
      exit 0 ;;
    *) echo "Unknown argument: $1" >&2; exit 2 ;;
  esac
done

# Use base 10 so an input like 08 isn't treated as octal by Bash arithmetic.
[[ "$interval" =~ ^[0-9]+$ ]] && (( 10#$interval >= 1 && 10#$interval <= 59 )) || {
  echo "ERROR: --interval must be 1..59" >&2; exit 2;
}
interval=$((10#$interval))

if [[ "$action" != install && ${#source_args[@]} -ne 0 ]]; then
  echo "ERROR: --config and --source-key are only used when installing or updating the job." >&2
  exit 2
fi

# Pass through unrelated crontab lines and remove only our marked block.
# Reject duplicate or unmatched markers rather than risk dropping other jobs.
strip_block() {
  awk -v b="$mark_begin" -v e="$mark_end" '
    $0==b {if (seen) exit 1; seen=1; inside=1; next}
    $0==e {if (!inside) exit 1; inside=0; next}
    !inside {print}
    END {if (inside) exit 1}
  ' || { echo "ERROR: malformed managed refresh block; crontab was not changed." >&2; return 1; }
}

# An absent crontab is a valid starting point. Permission errors and other
# failures must stop the script, not be mistaken for an empty crontab.
read_crontab() {
  local error_file result
  error_file="$(mktemp)"
  if result="$(crontab -l 2>"$error_file")"; then
    rm -f -- "$error_file"
    printf '%s\n' "$result"
  elif grep -qi '^no crontab for ' "$error_file"; then
    rm -f -- "$error_file"
  else
    cat "$error_file" >&2
    rm -f -- "$error_file"
    return 1
  fi
}

# Serialize installer runs across worktrees so they can't overwrite each
# other's crontab updates. Bash keeps fd 9 open until the script exits.
lock_schedule() {
  mkdir -p "$bin_dir"
  exec 9>"$bin_dir/.azure-artifacts-nuget-cron.lock"
  flock -w 30 9 || { echo "ERROR: could not lock the NuGet refresh schedule." >&2; exit 1; }
}

# Inspect registration and service health. The F# helper checks credential expiry separately.
if [[ "$action" == status ]]; then
  command -v crontab >/dev/null || { echo "ERROR: crontab is not installed" >&2; exit 1; }
  current="$(read_crontab)"
  strip_block <<<"$current" >/dev/null
  grep -Fxq "$mark_begin" <<<"$current" || { echo "ERROR: no managed refresh job" >&2; exit 1; }
  echo "Managed refresh job installed; log: $log"
  systemctl is-active --quiet crond || { echo "ERROR: crond is not active" >&2; exit 1; }
  systemctl is-enabled --quiet crond || { echo "ERROR: crond is not enabled at startup; run the installer with --update" >&2; exit 1; }
  [[ -f "$helper" && -r "$helper" ]] || { echo "ERROR: installed F# refresh helper not found; run the installer with --update" >&2; exit 1; }
  exit 0
fi

# Uninstall only the job and helper copies; keep the log, credentials, and crond.
if [[ "$action" == uninstall ]]; then
  command -v crontab >/dev/null || { echo "ERROR: crontab is not installed" >&2; exit 1; }
  if [[ $dry_run -eq 1 ]]; then
    echo "Would remove the managed cron job and installed helper."
    exit 0
  fi
  lock_schedule
  current="$(read_crontab)"
  unmanaged="$(strip_block <<<"$current")"
  printf '%s\n' "$unmanaged" | crontab -
  rm -f -- "$helper"
  echo "Removed the managed cron job and installed helper; log retained at $log."
  exit 0
fi

# A normal install leaves an existing job alone. Only --update replaces it.
if [[ $dry_run -eq 0 ]]; then
  lock_schedule
fi
if command -v crontab >/dev/null 2>&1; then
  current="$(read_crontab)"
  strip_block <<<"$current" >/dev/null
  if [[ $update -eq 0 ]] && grep -Fxq "$mark_begin" <<<"$current"; then
    echo "Managed refresh job already installed; use --status to check it or --update to replace it."
    exit 0
  fi
fi

# Read the repository config once. The scheduled job only needs the source name.
source_key="$(DOTNET_NOLOGO=1 dotnet fsi "$source_helper" -- source-key "${source_args[@]}")"

# Save the caller's Azure CLI path (which may be the Windows launcher).
# Cron uses a minimal PATH, so it cannot look up the CLI the same way.
az_cli="$(command -v "${AZ_CLI:-az}")" || {
  echo "ERROR: Azure CLI not found; install it or set AZ_CLI to its executable path" >&2
  exit 1
}
az_cli="$(realpath -e -- "$az_cli")"
# Quote arguments for the shell, then escape % separately: cron interprets an
# unescaped % as a newline before the shell sees the command.
printf -v az_arg '%q' "$az_cli"
printf -v helper_arg '%q' "$helper"
printf -v log_arg '%q' "$log"
printf -v source_key_arg '%q' "$source_key"
az_arg="${az_arg//%/\\%}"
helper_arg="${helper_arg//%/\\%}"
log_arg="${log_arg//%/\\%}"
source_key_arg="${source_key_arg//%/\\%}"
# Cron's */N counts from minute zero each hour, so gaps can vary if N
# doesn't divide 60. The helper skips token requests while credentials are fresh.
cron_line="*/$interval * * * * PATH=/usr/bin:/bin AZ_CLI=$az_arg dotnet fsi $helper_arg -- --refresh-only --source-key $source_key_arg >> $log_arg 2>&1"

if [[ $dry_run -eq 1 ]]; then
  echo "Would install $helper and add:"
  echo "$mark_begin"
  echo "$cron_line"
  echo "$mark_end"
  exit 0
fi

mkdir -p "$bin_dir" "$state_dir"

# Try a real refresh with a minimal environment before replacing the installed
# helper or job. --force bypasses the saved-expiry check, so a fresh token
# can't hide a broken Azure CLI path. This can update NuGet.Config and writes
# to the same log, but it does not prove that crond can launch the CLI.
echo "Checking credential refresh with the cron environment..."
if ! env -i HOME="$HOME" PATH=/usr/bin:/bin AZ_CLI="$az_cli" \
  dotnet fsi "$source_helper" -- --force --source-key "$source_key" >>"$log" 2>&1; then
  echo "ERROR: credential refresh failed in the cron environment; see $log. The crontab was not changed." >&2
  exit 1
fi

if ! command -v crontab >/dev/null 2>&1; then
  sudo dnf5 install --assumeyes cronie
fi
if ! systemctl is-active --quiet crond || ! systemctl is-enabled --quiet crond; then
  sudo systemctl enable --now crond
fi
# crontab - replaces the entire user table. Read it again after setup and
# append the new block to the lines that don't belong to this installer.
current="$(read_crontab)"
unmanaged="$(strip_block <<<"$current")"
install -m 644 "$source_helper" "$helper"
{ printf '%s\n' "$unmanaged"
  printf '%s\n' "$mark_begin" "$cron_line" "$mark_end"
} | crontab -
echo "Installed the managed refresh job; log: $log"
dotnet fsi "$helper" -- status --source-key "$source_key"
