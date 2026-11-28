{ pkgs ? import <nixpkgs> {} }:

pkgs.stdenvNoCC.mkDerivation rec {
  pname = "sqlite-wasi";
  version = "3540100";
  year = "2026";

  src = pkgs.fetchurl {
    url = "https://www.sqlite.org/${year}/sqlite-amalgamation-${version}.zip";
    sha256 = "sha256-CpyONDUtrUYAaqgoNtU4O/+dxryc5aYFU8Baow5q0fk=";
  };

  nativeBuildInputs = [
    pkgs.unzip
    pkgs.zig
  ];

  unpackPhase = ''
    unzip $src
    cd sqlite-amalgamation-${version}
  '';

  buildPhase = ''
    export ZIG_GLOBAL_CACHE_DIR=$TMPDIR/zig-cache
    export ZIG_LOCAL_CACHE_DIR=$TMPDIR/zig-local-cache

    zig cc -target wasm32-wasi -O3 -c sqlite3.c -o sqlite3.o \
      -DSQLITE_THREADSAFE=0 \
      -DSQLITE_OMIT_LOAD_EXTENSION \
      -DSQLITE_OMIT_WAL \
      -DSQLITE_ENABLE_MEMORY_MANAGEMENT \
      -DSQLITE_TEMP_STORE=3 \
      -DSQLITE_DEFAULT_SYNCHRONOUS=1 \
      -DSQLITE_DQS=0 \
      -DSQLITE_ENABLE_JSON1 \
      -DSQLITE_ENABLE_FTS5

    zig ar rcs libsqlite3.a sqlite3.o
  '';

  installPhase = ''
    mkdir -p $out/lib
    cp libsqlite3.a $out/lib/
  '';
}