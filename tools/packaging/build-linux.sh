#!/usr/bin/env bash
# Builds a Linux x64 release of fors: dist/fors-<version>-linux-x64.tar.gz.
#
# Run it from the repository's root inside debian:bookworm, as the release workflow does, so
# the binaries need no newer glibc than Debian 12's (2.36):
#
#   podman run --rm -v "$PWD:/src:Z" -w /src debian:bookworm tools/packaging/build-linux.sh 0.1.0
set -euo pipefail

version=${1:?usage: build-linux.sh <version>}
name="fors-$version-linux-x64"

export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y -qq --no-install-recommends \
  ca-certificates curl git clang-16 lld-16 zlib1g-dev libc6-dev > /dev/null
ln -sf /usr/bin/clang-16 /usr/local/bin/clang
ln -sf /usr/bin/clang-16 /usr/local/bin/cc
export CC=clang-16

# Rust, for the runtime library linked into every program
curl -sSf https://sh.rustup.rs | sh -s -- -y -q --profile minimal --target wasm32-unknown-unknown
export PATH="$HOME/.cargo/bin:$PATH"

# .NET, for the compiler
curl -sSfL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
bash /tmp/dotnet-install.sh --channel 10.0 --install-dir /opt/dotnet > /dev/null
export PATH="/opt/dotnet:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

cargo build --release --quiet --manifest-path runtime/Cargo.toml
cargo build --release --quiet --manifest-path runtime/Cargo.toml --target wasm32-unknown-unknown

rm -rf dist/publish "dist/$name" "dist/$name.tar.gz"
for project in Fors.Cli Fors.LanguageServer; do
  dotnet publish "src/$project" -c Release -r linux-x64 -p:Version="$version" \
    -p:CppCompilerAndLinker=clang-16 -o "dist/publish/$project" -v quiet -nologo
done

mkdir -p "dist/$name"
cp dist/publish/Fors.Cli/Fors.Cli "dist/$name/fors"
cp dist/publish/Fors.LanguageServer/Fors.LanguageServer "dist/$name/fors-language-server"
cp -r dist/publish/Fors.Cli/Std dist/publish/Fors.Cli/runtime "dist/$name/"
cp dist/publish/Fors.Cli/libe_sqlite3.so "dist/$name/"
cp LICENSE-MIT LICENSE-APACHE README.md "dist/$name/"
tar -C dist -czf "dist/$name.tar.gz" "$name"
echo "built dist/$name.tar.gz"
