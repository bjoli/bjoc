#!/bin/bash
# find-crossgen2.sh VERSION: prints the path of the crossgen2 for the .NET
# runtime VERSION, on this platform (`build_runtime.sh --rid`).
#
# - It is a NuGet package, which the .NET SDK does not come with. One that is
#   not in the package cache ($NUGET_PACKAGES, else ~/.nuget/packages) is
#   downloaded there by `dotnet restore`, from the sources NuGet is set up
#   with.
# - Fails, with the reason on stderr, when there is no such package.
set -euo pipefail

[ $# = 1 ] || { echo "usage: find-crossgen2.sh VERSION" >&2; exit 2; }
version=$1
rid=$("$(dirname "$0")/build_runtime.sh" --rid)
name=Microsoft.NETCore.App.Crossgen2.$rid
crossgen2="${NUGET_PACKAGES:-$HOME/.nuget/packages}/${name,,}/$version/tools/crossgen2"

if [ ! -x "$crossgen2" ]; then
    echo "find-crossgen2.sh: downloading $name $version" >&2
    project=$(mktemp -d)
    trap 'rm -rf "${project:?}"' EXIT
    cat > "$project/crossgen2.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net${version%%.*}.0</TargetFramework></PropertyGroup>
  <ItemGroup><PackageDownload Include="$name" Version="[$version]" /></ItemGroup>
</Project>
XML
    if ! dotnet restore "$project/crossgen2.csproj" > "$project/restore.log" 2>&1; then
        echo "find-crossgen2.sh: could not download $name $version:" >&2
        cat "$project/restore.log" >&2
        exit 1
    fi
fi
if [ ! -x "$crossgen2" ]; then
    echo "find-crossgen2.sh: no crossgen2 at $crossgen2" >&2
    exit 1
fi
echo "$crossgen2"
