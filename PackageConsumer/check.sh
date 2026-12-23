#!/bin/sh
# Builds the consumers against the Synqra packages in $1 and runs the console one. Restores into an empty packages folder
# and builds without the shared compiler, so neither a cached package nor a compiler that already loaded Synqra hides a fault.
set -eu
here=$(cd "$(dirname "$0")" && pwd)
version=$(ls "$1" | sed -n 's/^Synqra\.Model\.\(.*\)\.nupkg$/\1/p')
if [ -z "$version" ]; then
  echo "No Synqra.Model package in $1" >&2
  exit 1
fi
echo "Consuming Synqra $version from $1"
rm -rf "$here/feed" "$here/packages"
mkdir -p "$here/feed"
cp "$1"/*.nupkg "$here/feed/"
for project in PackageConsumer PackageConsumer.Wasm PackageConsumer.AllPackages; do
  rm -rf "$here/$project/bin" "$here/$project/obj"
  dotnet build "$here/$project" -c Release -nologo -tl:off --packages "$here/packages" -p:SynqraVersion="$version" -p:UseSharedCompilation=false
done
# Each generator package carries what it loads itself: the compiler may find a DLL missing from one beside the other.
lower=$(echo "$version" | tr '[:upper:]' '[:lower:]')
for generator in synqra.codegeneration synqra.binaryserializer.sourcegenerator; do
  for dll in Synqra.Utils Microsoft.Extensions.Logging.Abstractions Microsoft.Extensions.DependencyInjection.Abstractions System.Threading.AccessControl; do
    if [ ! -f "$here/packages/$generator/$lower/analyzers/dotnet/cs/$dll.dll" ]; then
      echo "$generator $version does not carry $dll.dll" >&2
      exit 1
    fi
  done
done
dotnet "$here/PackageConsumer/bin/Release/net10.0/PackageConsumer.dll"
