# Builds a Windows x64 release of fors: dist/fors-<version>-windows-x64.zip.
#
# Run it from the repository's root with Visual Studio's C++ tools (for .NET's native AOT), rustup
# (the MSVC toolchain) and .NET 10, as the release workflow does on GitHub's windows-latest:
#
#   pwsh tools/packaging/build-windows.ps1 0.1.0
param([Parameter(Mandatory = $true)][string]$Version)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

$name = "fors-$Version-windows-x64"

# the runtime library linked into every program, and the one for WebAssembly
rustup target add wasm32-unknown-unknown | Out-Null
cargo build --release --quiet --manifest-path runtime/Cargo.toml
cargo build --release --quiet --manifest-path runtime/Cargo.toml --target wasm32-unknown-unknown

Remove-Item -Recurse -Force -ErrorAction SilentlyContinue dist/publish, "dist/$name", "dist/$name.zip"
foreach ($project in 'Fors.Cli', 'Fors.LanguageServer') {
  dotnet publish "src/$project" -c Release -r win-x64 "-p:Version=$Version" -o "dist/publish/$project" -v quiet -nologo
}

New-Item -ItemType Directory -Force "dist/$name" | Out-Null
Copy-Item dist/publish/Fors.Cli/Fors.Cli.exe "dist/$name/fors.exe"
Copy-Item dist/publish/Fors.LanguageServer/Fors.LanguageServer.exe "dist/$name/fors-language-server.exe"
Copy-Item -Recurse dist/publish/Fors.Cli/Std, dist/publish/Fors.Cli/runtime "dist/$name/"
Copy-Item dist/publish/Fors.Cli/e_sqlite3.dll "dist/$name/"
Copy-Item LICENSE-MIT, LICENSE-APACHE, README.md "dist/$name/"
Compress-Archive -Path "dist/$name" -DestinationPath "dist/$name.zip"
Write-Output "built dist/$name.zip"
