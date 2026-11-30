configuration := "Release"
nupkgs_dir := "artifacts/nupkgs"
native_dir := "src/Glesity.Wasm.Sqlite/runtimes/wasi-wasm/native"

default:
    @just --list

build-native:
    nix build -f nix/sqlite-wasi.nix
    mkdir -p "{{native_dir}}"
    cp -f result/lib/libsqlite3.a "{{native_dir}}/libsqlite3.a"
    chmod +w "{{native_dir}}/libsqlite3.a"

build:
    dotnet build src/Glesity.Wasm.Sqlite/Glesity.Wasm.Sqlite.csproj -c {{configuration}}

test-wasi: build
    mkdir -p artifacts/wasi-test-data
    dotnet build tests/Glesity.Wasm.Sqlite.WasiTests/Glesity.Wasm.Sqlite.WasiTests.csproj -c {{configuration}}
    wasmtime run --dir artifacts/wasi-test-data::/data tests/Glesity.Wasm.Sqlite.WasiTests/bin/{{configuration}}/net10.0/wasi-wasm/publish/Glesity.Wasm.Sqlite.WasiTests.wasm

test: test-wasi
    dotnet test tests/Glesity.Wasm.Sqlite.Generator.Tests/Glesity.Wasm.Sqlite.Generator.Tests.csproj -c {{configuration}}

pack: build
    mkdir -p "{{nupkgs_dir}}"
    dotnet pack src/Glesity.Wasm.Sqlite/Glesity.Wasm.Sqlite.csproj -c {{configuration}} -o "{{nupkgs_dir}}" --no-build

clean:
    rm -rf artifacts result
    dotnet clean -c {{configuration}}