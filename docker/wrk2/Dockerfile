# wrk2 at the head of master (2019-09-24; it has no release tags), built from source. Build with this directory as the
# context:
#   docker build -t load-tester-lying-wrk2 docker/wrk2

FROM debian:trixie-20261123-slim@sha256:8aa5a7bf5a1955bddbe7d74fcdd0b91ab30e74362a8b73af672b0481b35b44a0 AS build
# hdr_histogram.c includes zlib.h, so the headers are needed to compile; the binary doesn't link zlib itself.
RUN apt-get update \
    && apt-get install -y --no-install-recommends build-essential libssl-dev zlib1g-dev \
    && rm -rf /var/lib/apt/lists/*
ADD --checksum=sha256:40fb577303ae83bfc211855880696b6e14daf1eaea2a684fe8cf2252c735b47e \
    https://github.com/giltene/wrk2/archive/44a94c17d8e6a0bac8559b53da76848e430cb7a7.tar.gz /tmp/wrk2.tar.gz
WORKDIR /src
RUN tar xzf /tmp/wrk2.tar.gz --strip-components=1
# The bundled LuaJIT 2.0.3 writes a corrupt ELF string table when it saves wrk.lua's bytecode as an object file: the
# symbol comes out as luaJIT_BC_wr, `require "wrk"` finds nothing, and every run panics with "attempt to index a nil
# value". Its C output is correct, so obj/bytecode.o is built from that first, and make then finds it up to date.
RUN make -j"$(nproc)" deps/luajit/src/libluajit.a \
    && mkdir -p obj \
    && (cd deps/luajit/src && ./luajit -b /src/src/wrk.lua /src/obj/bytecode.c) \
    && cc -c -o obj/bytecode.o obj/bytecode.c \
    && touch obj/bytecode.o
RUN make -j"$(nproc)" \
    && nm -D wrk | grep -q ' luaJIT_BC_wrk$'

FROM debian:trixie-20261123-slim@sha256:8aa5a7bf5a1955bddbe7d74fcdd0b91ab30e74362a8b73af672b0481b35b44a0
RUN apt-get update \
    && apt-get install -y --no-install-recommends libssl3t64 \
    && rm -rf /var/lib/apt/lists/*
COPY --from=build /src/wrk /usr/local/bin/wrk2
USER 65534
ENTRYPOINT ["wrk2"]
