#!/usr/bin/env bash
# Verify publishing replaces stale DLLs even when their timestamps are newer.
set -euo pipefail

repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
project="$repo_root/Jellyfin.Plugin.ImdbRatingsNg/Jellyfin.Plugin.ImdbRatingsNg.csproj"
publish_test_dir="$(mktemp -d)"
trap 'rm -rf -- "$publish_test_dir"' EXIT

dotnet publish "$project" --configuration Release --output "$publish_test_dir/expected" --nologo --verbosity quiet

assemblies=(
  Jellyfin.Plugin.ImdbRatingsNg.dll
  FluentMigrator.Abstractions.dll
  FluentMigrator.dll
  FluentMigrator.Runner.Core.dll
  FluentMigrator.Runner.SQLite.dll
  Microsoft.Data.Sqlite.dll
  SQLitePCLRaw.core.dll
  SQLitePCLRaw.batteries_v2.dll
  SQLitePCLRaw.provider.e_sqlite3.dll
)

mkdir "$publish_test_dir/repeated"
for assembly in "${assemblies[@]}"; do
  # Real upgrades can have older package timestamps. Simulate a stale, newer output.
  printf 'stale assembly from a previous publish\n' > "$publish_test_dir/repeated/$assembly"
  touch -d '+1 day' "$publish_test_dir/repeated/$assembly"
done

dotnet publish "$project" --configuration Release --no-restore --output "$publish_test_dir/repeated" --nologo --verbosity quiet

failed=0
for assembly in "${assemblies[@]}"; do
  if ! cmp --silent "$publish_test_dir/expected/$assembly" "$publish_test_dir/repeated/$assembly"; then
    printf 'Publish left a stale assembly: %s\n' "$assembly" >&2
    failed=1
  fi
done

if (( failed )); then
  exit 1
fi

printf 'Repeated publish replaced all %s stale plugin assemblies.\n' "${#assemblies[@]}"
