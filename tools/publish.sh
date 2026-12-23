#!/usr/bin/env bash
# Builds self-contained releases of the SchemaDiff CLI and web interface. They run on a machine
# without the .NET runtime. Each one is a single executable, the web build keeps wwwroot next to it.
#
# usage: tools/publish.sh [--archive] [rid ...]
#   rid        win-x64, linux-x64, osx-arm64 (default: all three)
#   --archive  also pack every rid into artifacts/schemadiff-<version>-<rid>.zip or .tar.gz
#
# Output: artifacts/publish/<rid>/cli and artifacts/publish/<rid>/web
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
out="$root/artifacts/publish"
version="1.0.0"
archive=false
rids=()

for argument in "$@"; do
  case "$argument" in
    --archive) archive=true ;;
    win-x64|linux-x64|osx-arm64|osx-x64|linux-arm64|win-arm64) rids+=("$argument") ;;
    *) echo "Unknown argument: $argument" >&2; exit 2 ;;
  esac
done
if [ ${#rids[@]} -eq 0 ]; then rids=(win-x64 linux-x64 osx-arm64); fi

for rid in "${rids[@]}"; do
  for project in Cli Web; do
    target="$out/$rid/$(echo "$project" | tr '[:upper:]' '[:lower:]')"
    echo "Publishing SchemaDiff.$project for $rid to $target"
    rm -rf "$target"
    # Single file with the native SqlClient library inside. Trimming is off because SqlClient
    # and ASP.NET Core use reflection that trimming would break. Compression is off as well: a
    # compressed osx-arm64 build crashed in the socket layer on its first connection.
    dotnet publish "$root/src/SchemaDiff.$project/SchemaDiff.$project.csproj" \
      --configuration Release --runtime "$rid" --self-contained true --output "$target" \
      -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
      -p:DebugType=none -p:Version="$version" \
      --nologo --verbosity quiet
  done

  if [ "$archive" = true ]; then
    name="schemadiff-$version-$rid"
    if [ "${rid%%-*}" = "win" ] && command -v zip > /dev/null; then
      (cd "$out/$rid" && rm -f "$root/artifacts/$name.zip" && zip -qr "$root/artifacts/$name.zip" cli web)
      echo "Archive: artifacts/$name.zip"
    else
      tar -czf "$root/artifacts/$name.tar.gz" -C "$out/$rid" cli web
      echo "Archive: artifacts/$name.tar.gz"
    fi
  fi
done

echo "Done. Run artifacts/publish/<rid>/cli/schemadiff help, or start artifacts/publish/<rid>/web/SchemaDiff.Web."
