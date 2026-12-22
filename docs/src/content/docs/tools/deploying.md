---
title: "Installing and deploying"
description: "Install a released fors, and build a Fors program in a container."
---

A Fors program builds into one native executable. It needs nothing from Fors to run, so a
deployment only needs the toolchain while building.

## Installing a release

Each release on [GitHub](https://github.com/forslang/fors/releases) has an archive for Linux
x64: `fors`, the language server `fors-language-server`, the standard library and the runtime
library programs are linked with. Unpack it anywhere and put `fors` on your `PATH`, keeping the
other files next to it:

```sh
curl -sSfL https://github.com/forslang/fors/releases/download/v0.1.7/fors-0.1.7-linux-x64.tar.gz | tar -xz
ln -s "$PWD/fors-0.1.7-linux-x64/fors" ~/.local/bin/fors
```

To build native executables, `fors` also needs `clang` (version 15 or later) on the `PATH`,
with the C library's development files (`libc6-dev` on Debian and Ubuntu); without clang,
`fors run` and `fors test` fail and say so, and `fors setup` says how to install it. `git` is
needed for packages. The
release needs glibc 2.34 or later (Debian 12, Ubuntu 22.04, Fedora 35, RHEL 9).

## Building in a container

`ghcr.io/forslang/fors` is an image with the toolchain: `fors`, `clang` and `git` on Debian 12.
Use it as the build stage, and run the executable on `debian:bookworm-slim`, which has the same
glibc:

```dockerfile title="Dockerfile"
FROM ghcr.io/forslang/fors:0.1.7 AS build
WORKDIR /app
COPY . .
RUN fors test && fors build -c release

FROM debian:bookworm-slim
COPY --from=build /app/build/release/my_api /usr/local/bin/my_api
EXPOSE 8080
CMD ["my_api"]
```

`fors build` fetches the project's packages first, as `fors.lock` says, and keeps its cache in
`~/.cache/fors`. A project's main program is built as `build/release/<project name>`.

Keep what is local out of the image:

```text title=".dockerignore"
build/
.fors/
.env
```

The executable needs no certificates for HTTPS calls (it carries its own root certificates), and
SQLite is built into it.

A server inside a container must listen on every address, not only the container's own
`127.0.0.1`: `http.Server(port: 8080, host: "0.0.0.0")`, or with sluss
`app >> sluss.serve_on(http.Server(port: 8080, host: "0.0.0.0"))`.

## Stopping

`docker stop` sends SIGTERM, and Ctrl+C sends SIGINT. A server stops on either gracefully: it
takes no new connections, lets the requests it is answering finish, and ends with exit code 0
(see [Web servers](../../guide/servers/#stopping)); a second signal, or ten seconds passing,
ends it at once. A program that isn't serving ends at once, with exit code 143 or 130. This
holds as a container's first process too, and through `fors run`, which passes SIGTERM on to
the program it runs.
