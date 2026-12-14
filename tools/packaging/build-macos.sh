#!/usr/bin/env bash
# Builds a macOS arm64 (Apple silicon) release of fors: dist/fors-<version>-macos-arm64.tar.gz.
#
# Run it from the repository's root on a Mac with Xcode's command line tools (clang), rustup
# and .NET 10, as the release workflow does on GitHub's macos-latest:
#
#   tools/packaging/build-macos.sh 0.1.0
set -euo pipefail

version=${1:?usage: build-macos.sh <version>}
name="fors-$version-macos-arm64"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

# the runtime library linked into every program, and the one for WebAssembly
rustup target add wasm32-unknown-unknown > /dev/null
cargo build --release --quiet --manifest-path runtime/Cargo.toml
cargo build --release --quiet --manifest-path runtime/Cargo.toml --target wasm32-unknown-unknown

rm -rf dist/publish "dist/$name" "dist/$name.tar.gz"
for project in Fors.Cli Fors.LanguageServer; do
  dotnet publish "src/$project" -c Release -r osx-arm64 -p:Version="$version" -o "dist/publish/$project" -v quiet -nologo
done

mkdir -p "dist/$name"
cp dist/publish/Fors.Cli/Fors.Cli "dist/$name/fors"
cp dist/publish/Fors.LanguageServer/Fors.LanguageServer "dist/$name/fors-language-server"
cp -r dist/publish/Fors.Cli/Std dist/publish/Fors.Cli/runtime "dist/$name/"
cp dist/publish/Fors.Cli/libe_sqlite3.dylib "dist/$name/"
cp LICENSE-MIT LICENSE-APACHE README.md "dist/$name/"
tar -C dist -czf "dist/$name.tar.gz" "$name"
echo "built dist/$name.tar.gz"
