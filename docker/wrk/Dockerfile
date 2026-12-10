# wrk 4.2.0 (the tag and master are the same commit), built from source. Build with this directory as the context:
#   docker build -t load-tester-lying-wrk docker/wrk

FROM debian:trixie-20261123-slim@sha256:8aa5a7bf5a1955bddbe7d74fcdd0b91ab30e74362a8b73af672b0481b35b44a0 AS build
RUN apt-get update \
    && apt-get install -y --no-install-recommends build-essential libssl-dev unzip \
    && rm -rf /var/lib/apt/lists/*
ADD --checksum=sha256:172dd2788b22b210d37a68f11c91e82fdba6583d2a544f04b398a66507031229 \
    https://github.com/wg/wrk/archive/a211dd5a7050b1f9e8a9870b95513060e72ac4a0.tar.gz /tmp/wrk.tar.gz
WORKDIR /src
RUN tar xzf /tmp/wrk.tar.gz --strip-components=1
# WITH_OPENSSL links Debian's OpenSSL instead of building the bundled 1.1.1i; no TLS is used here. The tarball has no
# git history, so the version is passed in.
RUN make -j"$(nproc)" WITH_OPENSSL=/usr VER=4.2.0

FROM debian:trixie-20261123-slim@sha256:8aa5a7bf5a1955bddbe7d74fcdd0b91ab30e74362a8b73af672b0481b35b44a0
RUN apt-get update \
    && apt-get install -y --no-install-recommends libssl3t64 \
    && rm -rf /var/lib/apt/lists/*
COPY --from=build /src/wrk /usr/local/bin/wrk
USER 65534
ENTRYPOINT ["wrk"]
