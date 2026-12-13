# The fors toolchain as an image to build Fors programs in: fors with its standard library and
# runtime, clang to compile and link, and git to fetch packages. Build the release archive
# first (build-linux.sh), then from the repository's root:
#
#   docker build -f tools/packaging/Dockerfile --build-arg VERSION=0.1.0 -t fors:0.1.0 dist
#
# A program built in it runs on debian:bookworm-slim, which has the same glibc.
FROM debian:bookworm-slim

ARG VERSION
LABEL org.opencontainers.image.source="https://github.com/forslang/fors" \
      org.opencontainers.image.description="The Fors toolchain, for building Fors programs" \
      org.opencontainers.image.licenses="MIT OR Apache-2.0"

RUN apt-get update \
 && apt-get install -y --no-install-recommends clang-16 lld-16 libc6-dev ca-certificates git \
 && rm -rf /var/lib/apt/lists/* \
 && ln -s /usr/bin/clang-16 /usr/local/bin/clang \
 && ln -s /usr/bin/wasm-ld-16 /usr/local/bin/wasm-ld

COPY fors-${VERSION}-linux-x64/ /opt/fors/
RUN ln -s /opt/fors/fors /usr/local/bin/fors

WORKDIR /app
